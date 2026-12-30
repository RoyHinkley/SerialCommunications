using System.Diagnostics;
using System.IO.Ports;

namespace SerialCommunications.Serial;

/// <summary>Owns one transport through acquisition, mediation, and shutdown.</summary>
/// <remarks>
/// Quarantine is terminal. No further transport operations are admitted, even for cleanup.
/// An already admitted call may remain blocked; dropping the reference is not proof of release.
/// </remarks>
internal sealed class TransportSession
{
    internal enum Phase { Acquisition, Mediation, Shutdown, Closed }
    internal enum OperationResult { Succeeded, Rejected, Failed, TimedOut, Quarantined }

    // Independent deadlines, distinct from ordinary serial read/write timeouts.
    internal sealed record AcquisitionTimeouts(TimeSpan Create, TimeSpan Subscribe, TimeSpan Open, TimeSpan Discard)
    {
        internal static AcquisitionTimeouts Default { get; } = new(
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));
    }

    internal sealed record MediationTimeouts(TimeSpan Read, TimeSpan Write, TimeSpan Query, TimeSpan Admission)
    {
        internal static MediationTimeouts Default { get; } = new(
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
    }

    // This gate protects admission and ownership only. Never invoke transport or consumer code under it.
    private readonly object gate = new();
    // These shared signals must outlive retirement: a late native completion, registered lane
    // caller, or captured communications waiter may still use them. Leave their SafeWaitHandles
    // to managed lifetime/finalization rather than closing them while any such reference survives.
    // Lane-private signals, in contrast, have an explicit last-participant disposal rule.
    private readonly ManualResetEvent drained = new(true);
    private readonly ManualResetEvent quarantineSignal = new(false);
    private readonly ManualResetEvent mediationStopped = new(false);
    private readonly ISerialTransportFactory factory;
    private readonly SerialPortSettings settings;
    private readonly AcquisitionTimeouts acquisitionTimeouts;
    private readonly MediationTimeouts mediationTimeouts;
    private MediationLane? receiveLane, transmitLane, controlLane;
    private int pendingPinChanges;
    private ISerialTransport? transport;
    private int phase = (int)Phase.Acquisition;
    private int quarantined;
    private int inFlight;
    private bool acquisitionStarted;
    private int admissionStopped;
    private bool retirementFinished;
    private bool dataSubscribed;
    private bool pinSubscribed;
    private bool errorSubscribed;
    private Action<TraceObservation, TraceFlags, bool>? reportDiagnostic;
    private Func<bool>? traceEnabled;

    public event Action<TransportSession, string>? Quarantined;
    public event SerialDataReceivedEventHandler? DataReceived;
    public event SerialPinChangedEventHandler? PinChanged;

    public TransportSession(ISerialTransportFactory factory, SerialPortSettings settings,
        AcquisitionTimeouts? acquisitionTimeouts = null, MediationTimeouts? mediationTimeouts = null,
        Action<TraceObservation, TraceFlags, bool>? reportDiagnostic = null, Func<bool>? traceEnabled = null)
    {
        this.reportDiagnostic = reportDiagnostic;
        this.traceEnabled = traceEnabled;
        this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
        this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
        this.acquisitionTimeouts = acquisitionTimeouts ?? AcquisitionTimeouts.Default;
        this.mediationTimeouts = mediationTimeouts ?? MediationTimeouts.Default;
        foreach (var deadline in new[] { this.mediationTimeouts.Read, this.mediationTimeouts.Write,
                                        this.mediationTimeouts.Query, this.mediationTimeouts.Admission })
            if (deadline <= TimeSpan.Zero || deadline.TotalMilliseconds > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(mediationTimeouts));
    }

    public string EndpointName => settings.PortName;
    internal bool RtsOwnedByHandshake => settings.Handshake is SerialHandshake.RequestToSend or SerialHandshake.RequestToSendXOnXOff;
    public TransportQuarantineTrace? QuarantineObservation { get; private set; }
    public Phase CurrentPhase => (Phase)Volatile.Read(ref phase);
    public bool IsQuarantined => Volatile.Read(ref quarantined) != 0;
    /// <summary>Remains valid after retirement and signaled after quarantine. Waiters must not dispose the session's shared handle.</summary>
    public WaitHandle QuarantineSignal => quarantineSignal;
    /// <summary>The most recent underlying operation exception, if any.</summary>
    public Exception? LastFailure { get; private set; }

    // The channel retains a retired session's capacity reservation until its retirement coordinator
    // has finished and every actually admitted transport operation has returned.
    public bool RetirementComplete
    {
        get { lock (gate) return retirementFinished && inFlight == 0; }
    }

    public void FinishRetirement()
    {
        lock (gate)
        {
            StopAdmissionLocked();
            DataReceived = null;
            PinChanged = null;
            reportDiagnostic = null;
            traceEnabled = null;
            retirementFinished = true;
        }
    }

    // The caller holds gate. A reservation captures ownership until the actual call returns,
    // not merely until a caller or shutdown waiter stops waiting.
    private void Admit()
    {
        if (inFlight++ == 0) drained.Reset();
    }

    private void Complete()
    {
        lock (gate)
            if (--inFlight == 0) drained.Set();
    }

    private OperationResult MediationStatus =>
        IsQuarantined ? OperationResult.Quarantined :
        CurrentPhase == Phase.Mediation && Volatile.Read(ref admissionStopped) == 0
            ? OperationResult.Succeeded : OperationResult.Rejected;

    private enum Lane { Receive, Transmit, Control }

    // One reusable worker and one request slot per lane. No queue of outstanding native calls.
    // Every admitted request reserves the session until the native invocation actually returns.
    private sealed class MediationLane
    {
        private readonly TransportSession owner;
        private readonly AutoResetEvent slot = new(true);
        private readonly AutoResetEvent requested = new(false);
        private readonly ManualResetEvent completed = new(false);
        private readonly WaitHandle[] admissionWaits, workerWaits, completionWaits;
        private Action? pending;
        private Exception? failure;
        private int callers;
        private bool exited;

        public MediationLane(TransportSession owner, string name)
        {
            this.owner = owner;
            admissionWaits = [owner.quarantineSignal, owner.mediationStopped, slot];
            workerWaits = [owner.quarantineSignal, owner.mediationStopped, requested];
            completionWaits = [owner.quarantineSignal, completed];
            try
            {
                new Thread(Run) { IsBackground = true, Name = $"serial_transport_{name}" }.Start();
            }
            catch
            {
                slot.Dispose(); requested.Dispose(); completed.Dispose();
                throw;
            }
        }

        // Only dispose the lane's handles once both the worker and every registered caller have left.
        // Registration is protected by the same gate as the transition out of mediation.
        private void DisposeIfFinished()
        {
            if (!exited || callers != 0) return;
            slot.Dispose(); requested.Dispose(); completed.Dispose();
        }

        public OperationResult Invoke<T>(string name, TimeSpan timeout, Func<ISerialTransport, T> operation, out T value,
            out Exception? operationFailure)
        {
            value = default!;
            operationFailure = null;
            lock (owner.gate)
            {
                var status = owner.MediationStatus;
                if (status != OperationResult.Succeeded) return status;
                callers++;
            }

            var ownsSlot = false;
            try
            {
                var admission = WaitHandle.WaitAny(admissionWaits, owner.mediationTimeouts.Admission);
                if (admission == WaitHandle.WaitTimeout)
                {
                    var status = owner.MediationStatus;
                    if (status != OperationResult.Succeeded) return status;
                    return owner.MediationTimeout(name, "waiting for execution slot", owner.mediationTimeouts.Admission);
                }
                if (admission != 2) return owner.MediationStatus;
                ownsSlot = true;

                T result = default!;
                lock (owner.gate)
                {
                    var status = owner.MediationStatus;
                    if (status != OperationResult.Succeeded) return status;
                    var current = owner.transport;
                    if (current is null) return OperationResult.Rejected;
                    failure = null;
                    completed.Reset();
                    pending = () => result = owner.ObserveOperation(name, timeout, () => operation(current),
                        reportSuccess: name is "read" or "write" or "set RTS" or "set DTR");
                    owner.Admit();
                    requested.Set();
                }

                // Ordinary shutdown rejects later admissions but lets this admitted operation
                // return within its own deadline. Quarantine releases the caller immediately.
                var wait = WaitHandle.WaitAny(completionWaits, timeout);
                if (wait == WaitHandle.WaitTimeout)
                    return owner.MediationTimeout(name, "executing operation", timeout);
                if (wait == 0) return OperationResult.Quarantined;

                lock (owner.gate)
                {
                    var status = owner.MediationStatus;
                    if (status != OperationResult.Succeeded) return status;
                    if (failure is not null)
                    {
                        owner.LastFailure = operationFailure = failure;
                        return OperationResult.Failed;
                    }
                    value = result;
                    return OperationResult.Succeeded;
                }
            }
            finally
            {
                if (ownsSlot) slot.Set();
                lock (owner.gate)
                {
                    callers--;
                    DisposeIfFinished();
                }
            }
        }

        private void Run()
        {
            try
            {
                while (true)
                {
                    WaitHandle.WaitAny(workerWaits);
                    Action? operation;
                    lock (owner.gate)
                    {
                        operation = pending;
                        pending = null;
                        if (operation is null)
                        {
                            if (owner.MediationStatus != OperationResult.Succeeded) return;
                            continue;
                        }
                    }

                    // A request admitted just before shutdown has a reservation. If it has not
                    // begun execution, skip it on shutdown/quarantine and release the reservation.
                    Exception? error = null;
                    try
                    {
                        if (owner.MediationStatus == OperationResult.Succeeded) operation();
                    }
                    catch (Exception e) { error = e; }
                    finally
                    {
                        lock (owner.gate)
                        {
                            failure = error;
                            owner.Complete();
                            completed.Set();
                        }
                    }

                    // Return to WaitAny even when stopping: a request might have been queued
                    // immediately after the prior completion, before the stop transition.
                }
            }
            finally
            {
                lock (owner.gate)
                {
                    exited = true;
                    DisposeIfFinished();
                }
            }
        }
    }

    private OperationResult MediationTimeout(string name, string stage, TimeSpan deadline)
    {
        var reason = $"transport {name} timed out {stage}; OS handle release is unconfirmed.";
        Quarantine(reason, new TimeoutException(reason), name, deadline);
        return OperationResult.TimedOut;
    }

    // Only this trusted internal reporter is invoked here; it queues public delivery asynchronously.
    // Serialize admission of records with quarantine so a late native return cannot publish a result.
    private void ReportDiagnostic(TraceObservation observation, TraceFlags flags = TraceFlags.Detail, bool error = false)
    {
        lock (gate)
        {
            if (!IsQuarantined)
                try { reportDiagnostic?.Invoke(observation, flags, error); }
                catch { /* Diagnostic bookkeeping must not change transport outcomes. */ }
        }
    }

    private T ObserveOperation<T>(string name, TimeSpan deadline, Func<T> operation, bool reportSuccess = true)
    {
        if (Volatile.Read(ref reportDiagnostic) is null || Volatile.Read(ref traceEnabled)?.Invoke() == false) return operation();
        var start = Stopwatch.GetTimestamp();
        if (reportSuccess)
            ReportDiagnostic(new TransportOperationTrace(name, TransportOperationStage.Starting, deadline, TimeSpan.Zero));
        try
        {
            var value = operation();
            if (reportSuccess)
                ReportDiagnostic(new TransportOperationTrace(name, TransportOperationStage.Returned, deadline, Stopwatch.GetElapsedTime(start)));
            return value;
        }
        catch (Exception e)
        {
            ReportDiagnostic(new TransportOperationTrace(name, TransportOperationStage.Faulted, deadline, Stopwatch.GetElapsedTime(start), e));
            throw;
        }
    }

    private OperationResult Query<T>(Lane kind, string name, TimeSpan timeout, Func<ISerialTransport, T> query, out T value) =>
        Query(kind, name, timeout, query, out value, out _);

    private OperationResult Query<T>(Lane kind, string name, TimeSpan timeout, Func<ISerialTransport, T> query, out T value,
        out Exception? operationFailure)
    {
        value = default!;
        operationFailure = null;
        MediationLane lane;
        lock (gate)
        {
            var status = MediationStatus;
            if (status != OperationResult.Succeeded) return status;
            try
            {
                lane = kind switch
                {
                    Lane.Receive => receiveLane ??= new(this, "receive"),
                    Lane.Transmit => transmitLane ??= new(this, "transmit"),
                    _ => controlLane ??= new(this, "control")
                };
            }
            catch (Exception e)
            {
                LastFailure = operationFailure = e;
                return OperationResult.Failed;
            }
        }
        return lane.Invoke(name, timeout, query, out value, out operationFailure);
    }

    private OperationResult Control<T>(string name, Func<ISerialTransport, T> query, out T value) =>
        Control(name, query, out value, out _);

    private OperationResult Control<T>(string name, Func<ISerialTransport, T> query, out T value, out Exception? failure) =>
        Query(Lane.Control, name, mediationTimeouts.Query, query, out value, out failure);

    public OperationResult GetAvailability(out bool value) => GetAvailability(out value, out _);
    public OperationResult GetAvailability(out bool value, out Exception? failure) => Control("availability", p => p.IsAvailable, out value, out failure);
    public OperationResult GetOpen(out bool value) => GetOpen(out value, out _);
    public OperationResult GetOpen(out bool value, out Exception? failure) => Control("open state", p => p.IsOpen, out value, out failure);
    public OperationResult GetBytesToRead(out int value) => GetBytesToRead(out value, out _);
    public OperationResult GetBytesToRead(out int value, out Exception? failure) =>
        Query(Lane.Receive, "bytes available", mediationTimeouts.Query, p => p.BytesToRead, out value, out failure);
    public OperationResult GetRts(out bool value) => GetRts(out value, out _);
    public OperationResult GetRts(out bool value, out Exception? failure) => Control("RTS state", p => p.RtsEnable, out value, out failure);
    public OperationResult SetRts(bool value) => Control("set RTS", p => p.RtsEnable = value, out _);
    public OperationResult GetDtr(out bool value) => GetDtr(out value, out _);
    public OperationResult GetDtr(out bool value, out Exception? failure) => Control("DTR state", p => p.DtrEnable, out value, out failure);
    public OperationResult SetDtr(bool value) => Control("set DTR", p => p.DtrEnable = value, out _);
    public OperationResult GetCts(out bool value) => GetCts(out value, out _);
    public OperationResult GetCts(out bool value, out Exception? failure) => Control("CTS state", p => p.CtsHolding, out value, out failure);
    public OperationResult GetDsr(out bool value) => GetDsr(out value, out _);
    public OperationResult GetDsr(out bool value, out Exception? failure) => Control("DSR state", p => p.DsrHolding, out value, out failure);
    public OperationResult GetDcd(out bool value) => GetDcd(out value, out _);
    public OperationResult GetDcd(out bool value, out Exception? failure) => Control("DCD state", p => p.CDHolding, out value, out failure);

    public OperationResult ReadBytes(byte[] buffer, int offset, int count, out int bytesRead) =>
        ReadBytes(buffer, offset, count, out bytesRead, out _);

    public OperationResult ReadBytes(byte[] buffer, int offset, int count, out int bytesRead, out Exception? operationFailure)
    {
        bytesRead = 0;
        operationFailure = null;
        var status = MediationStatus;
        if (status != OperationResult.Succeeded) return status;
        // A timed-out native call may still touch its buffer. Never give it the caller's array.
        var destination = buffer.AsSpan(offset, count);
        var scratch = new byte[count];
        status = Query(Lane.Receive, "read", mediationTimeouts.Read, p => p.Read(scratch, 0, count), out var received, out operationFailure);
        if (status != OperationResult.Succeeded) return status;
        if (received < 0 || received > count)
        {
            LastFailure = operationFailure = new IOException($"Transport reported an invalid read count: {received}.");
            return OperationResult.Failed;
        }
        scratch.AsSpan(0, received).CopyTo(destination);
        bytesRead = received;
        return status;
    }

    public OperationResult WriteBytes(byte[] buffer, int offset, int count) =>
        WriteBytes(buffer, offset, count, out _);

    // Return the exception for this invocation rather than relying on LastFailure, which another lane can overwrite.
    public OperationResult WriteBytes(byte[] buffer, int offset, int count, out Exception? operationFailure)
    {
        operationFailure = null;
        var status = MediationStatus;
        if (status != OperationResult.Succeeded) return status;
        var snapshot = buffer.AsSpan(offset, count).ToArray();
        return Query(Lane.Transmit, "write", mediationTimeouts.Write,
            p => { p.Write(snapshot, 0, snapshot.Length); return true; }, out _, out operationFailure);
    }

    // Native pin notifications are observations, not invitations to query the transport recursively.
    // Coalesce pending notification types until the channel's maintenance worker can sample signals.
    public SerialPinChange TakePinChanges() => (SerialPinChange)Interlocked.Exchange(ref pendingPinChanges, 0);

    private void ForwardDataReceived(object sender, SerialDataReceivedEventArgs e)
    {
        if (MediationStatus == OperationResult.Succeeded)
            DataReceived?.Invoke(this, e);
    }

    private void ForwardPinChanged(object sender, SerialPinChangedEventArgs e)
    {
        if (MediationStatus == OperationResult.Succeeded)
        {
            Interlocked.Or(ref pendingPinChanges, (int)e.EventType);
            PinChanged?.Invoke(this, e);
        }
    }

    // The OS callback reports evidence only. Do not query the driver, enter the lifecycle
    // lock, or treat a framing/parity notification as a loss of transport availability.
    private void ForwardErrorReceived(SerialLineError error)
    {
        if (MediationStatus == OperationResult.Succeeded || AcquisitionStatus == OperationResult.Succeeded)
            try { Volatile.Read(ref reportDiagnostic)?.Invoke(new SerialLineErrorTrace(error), TraceFlags.None, true); }
            catch { /* Do not propagate a diagnostic fault onto a driver callback thread. */ }
    }

    public void Quarantine(string reason) => Quarantine(reason, null);

    private void Quarantine(string reason, Exception? failure, string? operation = null, TimeSpan? deadline = null)
    {
        Action<TransportSession, string>? handlers;
        lock (gate)
        {
            if (IsQuarantined) return;
            if (failure is not null) LastFailure = failure;
            QuarantineObservation = new TransportQuarantineTrace(reason, operation, deadline);
            reportDiagnostic = null;
            traceEnabled = null;
            Volatile.Write(ref quarantined, 1);
            transport = null;
            DataReceived = null;
            PinChanged = null;
            handlers = Quarantined;
            Quarantined = null;
            quarantineSignal.Set();
            StopAdmissionLocked();
        }
        if (handlers is null) return;
        foreach (Action<TransportSession, string> handler in handlers.GetInvocationList())
            try { handler(this, reason); } catch { /* Observer faults do not undo quarantine. */ }
    }

    private OperationResult AcquisitionStatus =>
        IsQuarantined ? OperationResult.Quarantined :
        CurrentPhase == Phase.Acquisition && Volatile.Read(ref admissionStopped) == 0
            ? OperationResult.Succeeded : OperationResult.Rejected;

    /// <summary>Stops new acquisition or mediation admissions, without quarantining an outstanding operation.</summary>
    /// <remarks>Orderly shutdown remains permitted. The shutdown coordinator separately owns the release budget.</remarks>
    public void StopAdmission()
    {
        lock (gate) StopAdmissionLocked();
    }

    private void StopAdmissionLocked()
    {
        Volatile.Write(ref admissionStopped, 1);
        // The existing callers/workers retain their own lanes until they exit. No new caller
        // can capture them once admission stops, so the retired session need not retain them.
        receiveLane = transmitLane = controlLane = null;
        mediationStopped.Set();
    }

    public void AbandonAcquisition() => StopAdmission();

    // The calling coordinator waits, but the executing worker alone releases its admission.
    // If the worker has not been admitted when quarantine/abandonment occurs, it skips the call.
    private ExternalCallGuard.Result GuardCall(Action operation, TimeSpan timeout, string name,
        Func<bool> mayAdmit)
    {
        return ExternalCallGuard.Execute(() =>
        {
            lock (gate)
            {
                if (IsQuarantined || !mayAdmit()) return;
                Admit();
            }
            try { ObserveOperation(name, timeout, () => { operation(); return true; }); }
            finally { Complete(); }
        }, timeout, $"serial_transport_{name}", quarantineSignal);
    }

    private OperationResult AcquireStep(string name, TimeSpan timeout, Action operation)
    {
        var status = AcquisitionStatus;
        if (status != OperationResult.Succeeded) return status;
        var result = GuardCall(operation, timeout, name,
            () => AcquisitionStatus == OperationResult.Succeeded);
        if (result.Status == ExternalCallGuard.Outcome.TimedOut)
        {
            var reason = $"transport acquisition timed out during {name}; OS handle release is unconfirmed.";
            Quarantine(reason, new TimeoutException(reason), name, timeout);
            return OperationResult.TimedOut;
        }
        if (IsQuarantined || result.Status == ExternalCallGuard.Outcome.Quarantined)
            return OperationResult.Quarantined;
        if (result.Status == ExternalCallGuard.Outcome.Faulted)
        {
            LastFailure = result.Exception;
            return AcquisitionStatus == OperationResult.Succeeded ? OperationResult.Failed : AcquisitionStatus;
        }
        return AcquisitionStatus;
    }

    /// <summary>Acquires a fresh transport once, with an independent deadline for each external stage.</summary>
    public OperationResult Acquire()
    {
        lock (gate)
        {
            var status = AcquisitionStatus;
            if (status != OperationResult.Succeeded) return status;
            if (acquisitionStarted) return OperationResult.Rejected;
            acquisitionStarted = true;
            Admit(); // Reserve the acquisition sequence until the coordinator returns.
        }
        try
        {
            ReportDiagnostic(new PortSettingsTrace(settings));
            ISerialTransport? created = null;
            var result = AcquireStep("create", acquisitionTimeouts.Create, () =>
            {
                created = factory.Create(settings) ?? throw new InvalidOperationException("Transport factory returned null.");
                lock (gate)
                {
                    // After ordinary abandonment the transport still belongs to this session for
                    // orderly release. After quarantine the returned object must not be used.
                    if (!IsQuarantined) transport = created;
                }
            });
            if (result != OperationResult.Succeeded) return result;
            var candidate = created!;

            result = AcquireStep("subscribe_data", acquisitionTimeouts.Subscribe, () =>
            {
                candidate.DataReceived += ForwardDataReceived;
                dataSubscribed = true;
            });
            if (result != OperationResult.Succeeded) return result;

            result = AcquireStep("subscribe_pin", acquisitionTimeouts.Subscribe, () =>
            {
                candidate.PinChanged += ForwardPinChanged;
                pinSubscribed = true;
            });
            if (result != OperationResult.Succeeded) return result;

            result = AcquireStep("subscribe_error", acquisitionTimeouts.Subscribe, () =>
            {
                candidate.ErrorReceived += ForwardErrorReceived;
                errorSubscribed = true;
            });
            if (result != OperationResult.Succeeded) return result;

            result = AcquireStep("open", acquisitionTimeouts.Open, candidate.Open);
            if (result != OperationResult.Succeeded) return result;
            result = AcquireStep("discard_out", acquisitionTimeouts.Discard, candidate.DiscardOutBuffer);
            if (result != OperationResult.Succeeded) return result;
            result = AcquireStep("discard_in", acquisitionTimeouts.Discard, candidate.DiscardInBuffer);
            if (result != OperationResult.Succeeded) return result;

            lock (gate)
            {
                var status = AcquisitionStatus;
                if (status != OperationResult.Succeeded) return status;
                Volatile.Write(ref phase, (int)Phase.Mediation);
                return OperationResult.Succeeded;
            }
        }
        catch (Exception e)
        {
            LastFailure = e;
            return IsQuarantined ? OperationResult.Quarantined : OperationResult.Failed;
        }
        finally { Complete(); }
    }

    /// <summary>
    /// Stops admission, waits for outstanding operations, and releases the transport within a single
    /// shutdown budget. A timeout quarantines the session; no later transport operation is attempted.
    /// </summary>
    public OperationResult Shutdown(TimeSpan timeout, Action<string> reportError)
    {
        ArgumentNullException.ThrowIfNull(reportError);
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        var elapsed = Stopwatch.StartNew();
        lock (gate)
        {
            if (IsQuarantined) return OperationResult.Quarantined;
            if (CurrentPhase is Phase.Shutdown or Phase.Closed) return OperationResult.Rejected;
            Volatile.Write(ref phase, (int)Phase.Shutdown);
            StopAdmissionLocked();
        }

        TimeSpan Remaining()
        {
            var remaining = timeout - elapsed.Elapsed;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        OperationResult Timeout(string operation, TimeSpan budget)
        {
            var reason = $"transport shutdown timed out during {operation}; OS handle release is unconfirmed.";
            Quarantine(reason, new TimeoutException(reason), operation, budget);
            return OperationResult.TimedOut;
        }

        var drainBudget = Remaining();
        var drainStart = Stopwatch.GetTimestamp();
        ReportDiagnostic(new TransportOperationTrace("outstanding operations", TransportOperationStage.Starting, drainBudget, TimeSpan.Zero));
        var wait = WaitHandle.WaitAny([quarantineSignal, drained], drainBudget);
        if (wait == WaitHandle.WaitTimeout) return Timeout("outstanding operations", drainBudget);
        if (wait == 0 || IsQuarantined) return OperationResult.Quarantined;
        ReportDiagnostic(new TransportOperationTrace("outstanding operations", TransportOperationStage.Returned, drainBudget, Stopwatch.GetElapsedTime(drainStart)));

        ISerialTransport? retiring;
        lock (gate)
        {
            if (IsQuarantined) return OperationResult.Quarantined;
            retiring = transport;
            if (retiring is null)
            {
                Volatile.Write(ref phase, (int)Phase.Closed);
                return OperationResult.Succeeded;
            }
        }

        OperationResult Release(string name, Action operation)
        {
            if (IsQuarantined) return OperationResult.Quarantined;
            var remaining = Remaining();
            if (remaining <= TimeSpan.Zero) return Timeout(name, remaining);
            var result = GuardCall(operation, remaining, name, () => CurrentPhase == Phase.Shutdown);
            if (result.Status == ExternalCallGuard.Outcome.TimedOut) return Timeout(name, remaining);
            if (IsQuarantined || result.Status == ExternalCallGuard.Outcome.Quarantined)
                return OperationResult.Quarantined;
            if (result.Status == ExternalCallGuard.Outcome.Faulted)
            {
                LastFailure = result.Exception;
                reportError($"serial transport {name} exception: {result.Exception}");
                return OperationResult.Failed;
            }
            return OperationResult.Succeeded;
        }

        var failed = false;
        OperationResult Step(string name, Action operation)
        {
            var result = Release(name, operation);
            failed |= result == OperationResult.Failed;
            return result;
        }

        static bool MustStop(OperationResult result) =>
            result is OperationResult.TimedOut or OperationResult.Quarantined;

        OperationResult step;
        if (dataSubscribed)
        {
            step = Step("unsubscribe_data", () => retiring.DataReceived -= ForwardDataReceived);
            if (MustStop(step)) return step;
        }
        if (pinSubscribed)
        {
            step = Step("unsubscribe_pin", () => retiring.PinChanged -= ForwardPinChanged);
            if (MustStop(step)) return step;
        }
        if (errorSubscribed)
        {
            step = Step("unsubscribe_error", () => retiring.ErrorReceived -= ForwardErrorReceived);
            if (MustStop(step)) return step;
        }
        step = Step("close", retiring.Close);
        if (MustStop(step)) return step;
        step = Step("dispose", retiring.Dispose);
        if (MustStop(step)) return step;

        lock (gate)
        {
            if (IsQuarantined) return OperationResult.Quarantined;
            transport = null;
            if (!failed) Volatile.Write(ref phase, (int)Phase.Closed);
            return failed ? OperationResult.Failed : OperationResult.Succeeded;
        }
    }
}
