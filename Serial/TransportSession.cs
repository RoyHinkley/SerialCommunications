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

    // This gate protects admission and ownership only. Never invoke transport or consumer code under it.
    private readonly object gate = new();
    private readonly ManualResetEvent drained = new(true);
    private readonly ManualResetEvent quarantineSignal = new(false);
    private readonly ISerialTransportFactory factory;
    private readonly SerialPortSettings settings;
    private ISerialTransport? transport;
    private int phase = (int)Phase.Acquisition;
    private int quarantined;
    private int inFlight;
    private bool acquisitionStarted;
    private bool dataSubscribed;
    private bool pinSubscribed;

    public event Action<TransportSession, string>? Quarantined;
    public event SerialDataReceivedEventHandler? DataReceived;
    public event SerialPinChangedEventHandler? PinChanged;

    public TransportSession(ISerialTransportFactory factory, SerialPortSettings settings)
    {
        this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
        this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public Phase CurrentPhase => (Phase)Volatile.Read(ref phase);
    public bool IsQuarantined => Volatile.Read(ref quarantined) != 0;
    /// <summary>Remains signaled after quarantine. Waiters must not dispose the session's handle.</summary>
    public WaitHandle QuarantineSignal => quarantineSignal;
    /// <summary>The most recent underlying operation exception, if any.</summary>
    public Exception? LastFailure { get; private set; }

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
        CurrentPhase == Phase.Mediation ? OperationResult.Succeeded : OperationResult.Rejected;

    private OperationResult Query<T>(Func<ISerialTransport, T> query, out T value)
    {
        value = default!;
        ISerialTransport current;
        lock (gate)
        {
            var status = MediationStatus;
            if (status != OperationResult.Succeeded) return status;
            if (transport is null) return OperationResult.Rejected;
            current = transport;
            Admit();
        }
        try
        {
            if (IsQuarantined) return OperationResult.Quarantined;
            var result = query(current);
            lock (gate)
            {
                var status = MediationStatus;
                if (status == OperationResult.Succeeded) value = result;
                return status;
            }
        }
        catch (Exception e)
        {
            LastFailure = e;
            return IsQuarantined ? OperationResult.Quarantined : OperationResult.Failed;
        }
        finally { Complete(); }
    }

    private OperationResult Execute(Action<ISerialTransport> operation) =>
        Query(current => { operation(current); return true; }, out _);

    public OperationResult GetAvailability(out bool value) => Query(p => p.IsAvailable, out value);
    public OperationResult GetOpen(out bool value) => Query(p => p.IsOpen, out value);
    public OperationResult GetBytesToRead(out int value) => Query(p => p.BytesToRead, out value);
    public OperationResult GetRts(out bool value) => Query(p => p.RtsEnable, out value);
    public OperationResult SetRts(bool value) => Execute(p => p.RtsEnable = value);
    public OperationResult GetDtr(out bool value) => Query(p => p.DtrEnable, out value);
    public OperationResult SetDtr(bool value) => Execute(p => p.DtrEnable = value);
    public OperationResult GetCts(out bool value) => Query(p => p.CtsHolding, out value);
    public OperationResult GetDsr(out bool value) => Query(p => p.DsrHolding, out value);
    public OperationResult GetDcd(out bool value) => Query(p => p.CDHolding, out value);
    public OperationResult ReadBytes(byte[] buffer, int offset, int count, out int bytesRead) =>
        Query(p => p.Read(buffer, offset, count), out bytesRead);
    public OperationResult WriteBytes(byte[] buffer, int offset, int count) =>
        Execute(p => p.Write(buffer, offset, count));

    private void ForwardDataReceived(object sender, SerialDataReceivedEventArgs e)
    {
        if (MediationStatus == OperationResult.Succeeded)
            DataReceived?.Invoke(this, e);
    }

    private void ForwardPinChanged(object sender, SerialPinChangedEventArgs e)
    {
        if (MediationStatus == OperationResult.Succeeded)
            PinChanged?.Invoke(this, e);
    }

    public void Quarantine(string reason)
    {
        Action<TransportSession, string>? handlers;
        lock (gate)
        {
            if (IsQuarantined) return;
            Volatile.Write(ref quarantined, 1);
            transport = null;
            DataReceived = null;
            PinChanged = null;
            handlers = Quarantined;
            Quarantined = null;
            quarantineSignal.Set();
        }
        if (handlers is null) return;
        foreach (Action<TransportSession, string> handler in handlers.GetInvocationList())
            try { handler(this, reason); } catch { /* Observer faults do not undo quarantine. */ }
    }

    private OperationResult AcquisitionStatus =>
        IsQuarantined ? OperationResult.Quarantined :
        CurrentPhase == Phase.Acquisition ? OperationResult.Succeeded : OperationResult.Rejected;

    /// <summary>Acquires a fresh transport once, on the caller's acquisition worker.</summary>
    public OperationResult Acquire()
    {
        lock (gate)
        {
            var status = AcquisitionStatus;
            if (status != OperationResult.Succeeded) return status;
            if (acquisitionStarted) return OperationResult.Rejected;
            acquisitionStarted = true;
            Admit();
        }
        try
        {
            var created = factory.Create(settings);
            lock (gate)
            {
                if (IsQuarantined) return OperationResult.Quarantined;
                transport = created;
            }

            // The acquisition reservation prevents release until this sequence returns.
            // Check the phase before each subsequent external operation.
            if (AcquisitionStatus != OperationResult.Succeeded) return AcquisitionStatus;
            created.DataReceived += ForwardDataReceived;
            dataSubscribed = true;
            if (AcquisitionStatus != OperationResult.Succeeded) return AcquisitionStatus;
            created.PinChanged += ForwardPinChanged;
            pinSubscribed = true;
            if (AcquisitionStatus != OperationResult.Succeeded) return AcquisitionStatus;
            created.Open();
            if (AcquisitionStatus != OperationResult.Succeeded) return AcquisitionStatus;
            created.DiscardOutBuffer();
            if (AcquisitionStatus != OperationResult.Succeeded) return AcquisitionStatus;
            created.DiscardInBuffer();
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
        }

        TimeSpan Remaining()
        {
            var remaining = timeout - elapsed.Elapsed;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        OperationResult Timeout(string operation)
        {
            Quarantine($"transport shutdown timed out during {operation}; OS handle release is unconfirmed.");
            return OperationResult.TimedOut;
        }

        var wait = WaitHandle.WaitAny([quarantineSignal, drained], Remaining());
        if (wait == WaitHandle.WaitTimeout) return Timeout("outstanding operations");
        if (wait == 0 || IsQuarantined) return OperationResult.Quarantined;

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
            if (remaining <= TimeSpan.Zero) return Timeout(name);
            var result = ExternalCallGuard.Execute(() =>
            {
                // A delayed worker must not start a new call after quarantine.
                if (!IsQuarantined) operation();
            }, remaining, $"serial_transport_{name}", quarantineSignal);
            if (result.Status == ExternalCallGuard.Outcome.TimedOut) return Timeout(name);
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
