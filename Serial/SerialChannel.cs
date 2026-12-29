using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Ports;
using System.Threading.Channels;
using SerialCommunications.Serial.Protocol;

namespace SerialCommunications.Serial;

/// <summary>Snapshot of serial modem/control signal state.</summary>
/// <param name="Rts">Request-to-send output state.</param>
/// <param name="Cts">Clear-to-send input state.</param>
/// <param name="Dtr">Data-terminal-ready output state.</param>
/// <param name="Dsr">Data-set-ready input state.</param>
/// <param name="Dcd">Carrier-detect input state.</param>
/// <param name="Ring">Whether the triggering pin notification was a ring indication.</param>
public readonly record struct SerialSignalState(bool Rts, bool Cts, bool Dtr, bool Dsr, bool Dcd, bool Ring)
{
    public override string ToString() => $"RTS={(Rts ? 1 : 0)} CTS={(Cts ? 1 : 0)} DTR={(Dtr ? 1 : 0)} DSR={(Dsr ? 1 : 0)} DCD={(Dcd ? 1 : 0)} RI={(Ring ? 1 : 0)}";
}

/// <summary>Coordinates serial transport ownership, message processing, pacing, recovery, and diagnostics.</summary>
/// <remarks>
/// Connection intent, transport availability, and communications health are independent. A requested connection
/// may temporarily own no transport while automatic recovery is active; malformed messages and failed checks do
/// not by themselves imply transport loss.
/// Public notifications are delivered asynchronously. Lifecycle, signal and diagnostic notifications share
/// one FIFO dispatcher; receive messages use a separate dispatcher. Handlers run serially within each
/// dispatcher and must return promptly to avoid delaying later notifications or accumulating queued work.
/// Notification delivery may lag current channel state. No internal communications worker waits for a handler.
/// </remarks>
public sealed class SerialChannel : IDisposable
{
    private static readonly TimeSpan AvailabilityPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan WorkerJoinTimeout = TimeSpan.FromMilliseconds(250);
    private static long instanceCount;

    /// <summary>Port settings used for subsequent acquisitions.</summary>
    public SerialPortSettings PortSettings { get; set; }

    /// <summary>Minimum delay in milliseconds between complete messages; -1 disables message-level pacing.</summary>
    public int MillisecondsBetweenMessages { get; set; } = -1;

    /// <summary>Minimum delay in milliseconds between transmitted bytes; -1 writes each frame in one operation.</summary>
    public int MillisecondsBetweenBytes { get; set; } = -1;

    /// <summary>Receive silence interval in milliseconds; values below one are treated as one when a receive session is created.</summary>
    public int MaximumMillisecondsSilenceInMessage { get; set; } = 5;

    /// <summary>Policy used for automatic reacquisition after transport loss.</summary>
    public SerialRecoveryPolicy RecoveryPolicy { get; set; } = SerialRecoveryPolicy.Default;

    /// <summary>
    /// Maximum number of outstanding abandoned sessions tolerated when starting another acquisition.
    /// Default 1; 0 requires all abandoned transport work to return first. If the new session also hangs,
    /// up to one additional abandoned session may result. Lowering the limit affects future admission only.
    /// </summary>
    public int MaximumOutstandingAbandonedSessions
    {
        get => Volatile.Read(ref maximumOutstandingAbandonedSessions);
        set
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            Volatile.Write(ref maximumOutstandingAbandonedSessions, value);
        }
    }

    /// <summary>Lifetime operational counters for this channel.</summary>
    public SerialChannelTelemetry Telemetry { get; } = new();

    /// <summary>Reports that a transport was acquired and a communications session became usable.</summary>
    public event EventHandler? Connected;

    /// <summary>Reports the start of intentional release or loss of a previously connected session.</summary>
    public event EventHandler? Disconnecting;

    /// <summary>Raised asynchronously for each framed message admitted by the active invalid-message policy.</summary>
    public event Action<ReceivedData>? DataReceived;

    /// <summary>Reports a snapshot of changed modem/control signal state; rapidly repeated pin notifications may coalesce before sampling.</summary>
    public event Action<SerialSignalState>? SignalsChanged;

    /// <summary>Human-readable operational and diagnostic trace stream.</summary>
    public event Action<string, TraceFlags>? Trace;

    /// <summary>Reports communications-layer errors and rejected operations without throwing them through worker threads.</summary>
    public event Action<string>? Error;

    /// <summary>Elapsed milliseconds since the current transmit session's last completed write or session start.</summary>
    public double MillisecondsSinceLastTx => txSession?.Stopwatch.Elapsed.TotalMilliseconds ?? 0;

    /// <summary>Elapsed milliseconds since bytes were last acquired; zero until the receive stopwatch has run.</summary>
    public double MillisecondsSinceLastRx => rxSw.Elapsed.TotalMilliseconds;

    /// <summary>Whether the caller currently intends this channel to remain connected.</summary>
    public bool ConnectionRequested { get; private set; }

    /// <summary>Current transport lifecycle state, independent of communications health.</summary>
    public SerialConnectionState ConnectionState { get => connectionState; private set => connectionState = value; }

    /// <summary>Whether automatic recovery is actively retrying an unavailable requested connection.</summary>
    public bool RecoveryActive => recoveryActive && !capacityExhausted && ConnectionRequested && ConnectionState == SerialConnectionState.Unavailable;

    /// <summary>Attempts made in the current recovery period; reset when a new period begins.</summary>
    public int RecoveryAttempts { get; private set; }

    /// <summary>Wall-clock start of the current recovery period, or null before any recovery period has begun.</summary>
    public DateTimeOffset? RecoveryStartedAt { get; private set; }

    /// <summary>Whether the channel currently owns a usable session according to the latest connection observations.</summary>
    /// <remarks>Non-blocking managed observation; actual endpoint availability and open state are checked by maintenance.</remarks>
    public bool Ready
    {
        get
        {
            var current = port;
            return ConnectionState == SerialConnectionState.Connected &&
                   current is not null && ReferenceEquals(current, port) &&
                   current.CurrentPhase == TransportSession.Phase.Mediation && !current.IsQuarantined;
        }
    }

    /// <summary>Whether the current transmit session is writing or has queued commands.</summary>
    public bool HaveWork => txSession?.HaveWork == true;

    /// <summary>Whether the channel is ready and has transmit work.</summary>
    public bool Busy => Ready && HaveWork;

    /// <summary>Whether the channel is not busy; this may be true while disconnected.</summary>
    public bool Idle => !Busy;

    /// <summary>Whether the channel is ready and has no transmit work.</summary>
    public bool Free => Ready && !HaveWork;

    /// <summary>Protocol snapshot currently used for new transmit frames and receive decoding.</summary>
    public SerialProtocolSettings ProtocolSettings => protocolSettings;

    /// <summary>Protocol snapshot staged to take effect at the next safe receive-message boundary, if any.</summary>
    public SerialProtocolSettings? PendingProtocolSettings => pendingProtocolSettings;

    private readonly long instanceNumber = Interlocked.Increment(ref instanceCount);
    private readonly ISerialTransportFactory transportFactory;
    private readonly TransportSession.AcquisitionTimeouts? acquisitionTimeouts;
    private readonly TransportSession.MediationTimeouts? mediationTimeouts;
    private readonly HashSet<TransportSession> retiredSessions = [];
    private int maximumOutstandingAbandonedSessions = 1;
    private volatile bool capacityExhausted;
    private readonly object lifecycleLock = new();
    private readonly object protocolLock = new();
    private readonly Channel<Action> notifications = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions
    {
        SingleReader = true,
        AllowSynchronousContinuations = false
    });
    private volatile TransportSession? port;
    private volatile SerialConnectionState connectionState = SerialConnectionState.Disconnected;
    private SerialMessagePipeline? receivePipeline;
    private volatile bool active;
    private bool disposed;
    private volatile TxSession? txSession;
    private AcquisitionAttempt? acquisitionAttempt;
    private Thread? recoveryThread;
    private volatile bool recoveryActive;
    private readonly AutoResetEvent recoverySignal = new(false);
    private readonly Stopwatch rxSw = new(), recoverySw = new();
    private SerialSignalState? lastSignalState;
    private SerialProtocolSettings protocolSettings = SerialProtocolSettings.None();
    private SerialProtocolSettings? pendingProtocolSettings;
    private string? recoveryFailureSignature;
    private int repeatedRecoveryFailures;

    private sealed class TxSession(TransportSession transport, SerialProtocolSettings protocolSettings) : IDisposable
    {
        private int active = 1;
        private int transmitting;
        private SerialProtocolSettings protocolSettings = protocolSettings;
        public TransportSession Transport { get; } = transport;
        public SerialProtocolSettings ProtocolSettings => Volatile.Read(ref protocolSettings);
        public ConcurrentQueue<byte[]> Queue { get; } = new();
        public AutoResetEvent Signal { get; } = new(false);
        public ManualResetEvent StopSignal { get; } = new(false);
        public Stopwatch Stopwatch { get; } = new();
        public Thread? Thread { get; set; }
        public bool Active => Volatile.Read(ref active) != 0;
        public bool HaveWork => Volatile.Read(ref transmitting) != 0 || !Queue.IsEmpty;
        public void SetProtocolSettings(SerialProtocolSettings value) => Volatile.Write(ref protocolSettings, value);
        public void SetTransmitting(bool value) => Volatile.Write(ref transmitting, value ? 1 : 0);
        public void Stop()
        {
            Interlocked.Exchange(ref active, 0);
            try { StopSignal.Set(); } catch (ObjectDisposedException) { }
            try { Signal.Set(); } catch (ObjectDisposedException) { }
        }
        public void Dispose() { Signal.Dispose(); StopSignal.Dispose(); }
    }

    private sealed class AcquisitionAttempt(TransportSession transport, bool recovery)
    {
        private int abandoned;
        private int published;
        public TransportSession Transport { get; } = transport;
        public bool Recovery { get; } = recovery;
        public ManualResetEventSlim Completion { get; } = new(false);
        public bool Abandoned => Volatile.Read(ref abandoned) != 0;
        public bool Published => Volatile.Read(ref published) != 0;
        public void Abandon() { Interlocked.Exchange(ref abandoned, 1); Completion.Set(); }
        public void Complete(bool wasPublished)
        {
            if (wasPublished) Interlocked.Exchange(ref published, 1);
            Completion.Set();
        }
    }

    /// <summary>Creates a channel from serial-port settings using the default protocol and recovery behavior.</summary>
    public SerialChannel(SerialPortSettings portSettings) : this(portSettings, new SerialPortTransportFactory()) { }

    /// <summary>Creates a channel from a complete reusable configuration snapshot.</summary>
    public SerialChannel(SerialChannelConfiguration configuration) : this(configuration, new SerialPortTransportFactory()) { }

    internal SerialChannel(SerialPortSettings portSettings, ISerialTransportFactory transportFactory,
        TransportSession.AcquisitionTimeouts? acquisitionTimeouts = null,
        TransportSession.MediationTimeouts? mediationTimeouts = null)
    {
        PortSettings = portSettings ?? throw new ArgumentNullException(nameof(portSettings));
        this.transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
        this.acquisitionTimeouts = acquisitionTimeouts;
        this.mediationTimeouts = mediationTimeouts;
        var reader = notifications.Reader;
        _ = Task.Run(() => DeliverNotifications(reader));
    }
    internal SerialChannel(SerialChannelConfiguration configuration, ISerialTransportFactory transportFactory)
        : this((configuration ?? throw new ArgumentNullException(nameof(configuration))).PortSettings, transportFactory)
    {
        MillisecondsBetweenMessages = configuration.MillisecondsBetweenMessages;
        MillisecondsBetweenBytes = configuration.MillisecondsBetweenBytes;
        MaximumMillisecondsSilenceInMessage = configuration.MaximumMillisecondsSilenceInMessage;
        RecoveryPolicy = configuration.RecoveryPolicy;
        MaximumOutstandingAbandonedSessions = configuration.MaximumOutstandingAbandonedSessions;
        ApplyProtocolSettings(configuration.ProtocolSettings);
    }

    /// <summary>Creates a channel for a named port using otherwise default serial settings.</summary>
    public SerialChannel(string portName, int baudRate = 115200) : this(new SerialPortSettings(portName, baudRate)) { }

    /// <summary>Queues one payload P for transmission using the protocol snapshot active when the transmit worker accepts it.</summary>
    /// <returns>False for an empty payload or when no active transmit session exists; otherwise whether the channel is currently ready.</returns>
    public bool Command(ReadOnlySpan<byte> command)
    {
        ThrowIfDisposed();
        if (command.IsEmpty) return false;
        var session = txSession;
        if (session is null || !session.Active || session.Transport.IsQuarantined) return false;
        var bytes = command.ToArray();
        ReportTrace($"received Command \"{BinaryDataFormatter.ToEscapedText(bytes)}\"", TraceFlags.Detail);
        session.Queue.Enqueue(bytes);
        try { session.Signal.Set(); }
        catch (ObjectDisposedException) when (!session.Active || session.Transport.IsQuarantined) { return false; }
        return Ready;
    }

    /// <summary>Applies protocol settings immediately when safe, otherwise stages them for the next receive-message boundary.</summary>
    /// <remarks>Following bytes in the same transport chunk are decoded with the replacement after the old decoder completes its buffered message.</remarks>
    public bool StageProtocolSettings(SerialProtocolSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (lifecycleLock)
        {
            ThrowIfDisposed();
            SerialMessagePipeline? pipeline;
            lock (protocolLock)
            {
                pendingProtocolSettings = settings;
                pipeline = receivePipeline;
                if (pipeline is null) { ApplyProtocolSettings(settings); pendingProtocolSettings = null; return true; }
            }
            var current = port;
            pipeline.StageDecoder(settings.CreateMessageDecoder(), () => ApplyStagedProtocolSettings(current, settings));
        }
        return true;
    }

    /// <summary>Requests a connection and waits for the current acquisition attempt to complete.</summary>
    /// <remarks>
    /// A failed initial acquisition leaves connection intent set and automatic recovery may continue. Calls made
    /// while already connecting or connected are rejected, reported through <see cref="Error"/>, and return false.
    /// Call <see cref="Disconnect"/> first to abandon an in-progress acquisition intentionally.
    /// Returns false without starting a new attempt if outstanding abandoned work exhausts session capacity.
    /// </remarks>
    public bool Connect()
    {
        AcquisitionAttempt? attempt;
        lock (lifecycleLock)
        {
            ThrowIfDisposed();
            if (ConnectionState == SerialConnectionState.Connecting || acquisitionAttempt is not null)
            {
                ReportError("Connect requested while the channel is already connecting.");
                return false;
            }
            if (ConnectionState == SerialConnectionState.Connected)
            {
                ReportError("Connect requested while the channel is already connected.");
                return false;
            }
            ConnectionRequested = true;
            attempt = StartAcquisition(false);
            StartConnectionMaintenance();
        }
        if (attempt is null) return false;
        attempt.Completion.Wait();
        return attempt.Published;
    }

    // Called only with lifecycleLock held. Retain retired sessions until both their retirement
    // coordinator and all admitted transport operations have finished.
    private void TrackRetired(TransportSession session)
    {
        if (disposed) return;
        retiredSessions.RemoveWhere(s => s.RetirementComplete);
        retiredSessions.Add(session);
    }

    private AcquisitionAttempt? StartAcquisition(bool recovery)
    {
        retiredSessions.RemoveWhere(s => s.RetirementComplete);
        var maximum = MaximumOutstandingAbandonedSessions;
        if (retiredSessions.Count > maximum)
        {
            if (!recovery) BeginRecoveryPeriod();
            ConnectionState = SerialConnectionState.Unavailable;
            var report = !capacityExhausted || !recovery;
            capacityExhausted = true;
            if (report)
                ReportError($"acquisition suspended: {retiredSessions.Count} retired sessions with outstanding work exceed the configured tolerance of {maximum}.");
            return null;
        }
        capacityExhausted = false;
        if (recovery)
        {
            RecoveryAttempts++;
            Telemetry.RecordRecoveryAttempt();
        }
        ConnectionState = SerialConnectionState.Connecting;
        if (!recovery || repeatedRecoveryFailures < 3)
            ReportTrace(recovery ? "recovery connection attempt..." : "connecting...", recovery ? TraceFlags.Detail : TraceFlags.None);
        try
        {
            var attempt = new AcquisitionAttempt(CreateTransportSession(), recovery);
            acquisitionAttempt = attempt;
            _ = StartThread(() => AcquireTransport(attempt), "transport_acquisition");
            return attempt;
        }
        catch (Exception e)
        {
            acquisitionAttempt = null;
            if (recovery) RecordRecoveryFailure(e); else ReportError($"Connect failed: {e}");
            ConnectionState = SerialConnectionState.Unavailable;
            if (!recovery) BeginRecoveryPeriod();
            return null;
        }
    }

    private TransportSession CreateTransportSession()
    {
        var session = new TransportSession(transportFactory, PortSettings, acquisitionTimeouts, mediationTimeouts);
        session.Quarantined += OnSessionQuarantined;
        return session;
    }

    private void OnSessionQuarantined(TransportSession session, string reason)
    {
        // Wake maintenance before queuing the diagnostic. No consumer code runs on this path.
        if (ReferenceEquals(port, session) && ConnectionRequested && !disposed &&
            ConnectionState == SerialConnectionState.Connected)
            try { recoverySignal.Set(); } catch (ObjectDisposedException) { }
        var handlers = Error;
        if (handlers is not null)
        {
            var entry = $"SerialChannel @{session.EndpointName} ERROR: transport session quarantined: {reason}";
            QueueError(handlers, entry);
        }
    }

    private void AcquireTransport(AcquisitionAttempt attempt)
    {
        Exception? failure = null;
        SerialSignalState? initialSignals = null;
        try
        {
            attempt.Transport.DataReceived += RxDetected;
            attempt.Transport.PinChanged += PinChanged;
            var result = attempt.Transport.Acquire();
            if (result != TransportSession.OperationResult.Succeeded)
                failure = attempt.Transport.LastFailure ?? new IOException($"transport acquisition returned {result}.");
            else
            {
                // Verify the open state and sample the initial signals before publication, without
                // holding lifecycleLock. An ordinary modem-query error is not a transport loss.
                result = attempt.Transport.GetOpen(out var isOpen);
                if (result != TransportSession.OperationResult.Succeeded || !isOpen)
                    failure = attempt.Transport.LastFailure ?? new IOException($"transport open-state verification returned {result}, open={isOpen}.");
                else if (TryReadSignals(attempt.Transport, false, out var state))
                    initialSignals = state;
            }
        }
        catch (Exception e) { failure = e; }

        var published = false;
        lock (lifecycleLock)
        {
            var current = ReferenceEquals(acquisitionAttempt, attempt);
            if (current) acquisitionAttempt = null;
            if (failure is null && attempt.Transport.IsQuarantined)
                failure = new IOException("transport was quarantined before publication.");
            if (failure is null && current && !attempt.Abandoned && !disposed && ConnectionRequested)
            {
                port = attempt.Transport;
                pendingProtocolSettings = null;
                CreateCommsSession();
                active = true;
                var session = txSession!;
                session.Thread = StartThread(() => Transmit(session), "transmit");
                ConnectionState = SerialConnectionState.Connected;
                if (attempt.Recovery)
                {
                    Telemetry.RecordSuccessfulRecovery();
                    ReportTrace($"connection recovered after {RecoveryAttempts} attempt{(RecoveryAttempts == 1 ? "" : "s")} and {recoverySw.Elapsed.TotalSeconds:0.0} s.");
                    recoveryFailureSignature = null;
                    repeatedRecoveryFailures = 0;
                }
                else ReportTrace("connected.");
                if (initialSignals is { } state) PublishSignalState(state, force: true);
                Dispatch(Connected, nameof(Connected));
                published = true;
            }
            else
            {
                TrackRetired(attempt.Transport);
                if (failure is not null && current && !attempt.Abandoned && !disposed && ConnectionRequested)
                {
                    if (attempt.Recovery) RecordRecoveryFailure(failure); else ReportError($"Connect failed: {failure}");
                    ConnectionState = SerialConnectionState.Unavailable;
                    if (!attempt.Recovery) BeginRecoveryPeriod();
                }
            }
        }

        try
        {
            if (!published) ReleaseAcquisitionTransport(attempt.Transport);
        }
        finally { attempt.Complete(published); }
    }

    private void ReleaseAcquisitionTransport(TransportSession transport)
    {
        try
        {
            transport.DataReceived -= RxDetected;
            transport.PinChanged -= PinChanged;
            transport.Shutdown(TimeSpan.FromSeconds(5), ReportError);
        }
        finally { transport.FinishRetirement(); }
    }

    private void AbandonAcquisition()
    {
        var attempt = acquisitionAttempt;
        acquisitionAttempt = null;
        if (attempt is null) return;
        attempt.Transport.AbandonAcquisition();
        TrackRetired(attempt.Transport);
        attempt.Abandon();
    }

    /// <summary>Clears connection intent, abandons any acquisition, stops recovery, and releases the current transport.</summary>
    /// <remarks>Repeated calls and calls after disposal are harmless. A stuck old transmit worker is isolated rather than allowed to retain the new session.</remarks>
    /// <returns>False only when teardown encountered an error or a worker could not be joined within the bounded teardown interval.</returns>
    public bool Disconnect()
    {
        Thread? maintenance;
        lock (lifecycleLock)
        {
            if (disposed) return true;
            ConnectionRequested = false;
            AbandonAcquisition();
            maintenance = StopConnectionMaintenance();
        }
        JoinWorker(maintenance);

        lock (lifecycleLock)
        {
            if (disposed) return true;
            if (ConnectionState == SerialConnectionState.Disconnected && port is null && !WorkersAlive) return true;
            var wasConnected = ConnectionState == SerialConnectionState.Connected;
            ConnectionState = SerialConnectionState.Disconnecting;
            ReportTrace("disconnecting...");
            if (wasConnected) Dispatch(Disconnecting, nameof(Disconnecting));
            var success = StopWorkersAndReleaseTransport();
            lastSignalState = null;
            ConnectionState = SerialConnectionState.Disconnected;
            ReportTrace("disconnected.");
            return success;
        }
    }

    /// <summary>Waits for transmit work in the current session to become idle, stop, or be quarantined.</summary>
    public void WaitForIdle()
    {
        ThrowIfDisposed();
        var session = txSession;
        if (session is null) return;
        WaitHandle[] waits = [session.Transport.QuarantineSignal, session.StopSignal];
        try
        {
            while (ReferenceEquals(txSession, session) && session.Active && Ready && session.HaveWork)
                if (WaitHandle.WaitAny(waits, 5) != WaitHandle.WaitTimeout) return;
        }
        catch (ObjectDisposedException) when (!session.Active) { }
    }

    private void StartConnectionMaintenance()
    {
        if (recoveryThread?.IsAlive == true) { recoverySignal.Set(); return; }
        recoveryActive = true;
        recoveryThread = StartThread(MaintainConnection, "connection_maintenance");
    }
    private Thread? StopConnectionMaintenance()
    {
        recoveryActive = false;
        capacityExhausted = false;
        recoverySignal.Set();
        var thread = recoveryThread;
        recoveryThread = null;
        return thread;
    }
    private void BeginRecoveryPeriod()
    {
        RecoveryAttempts = 0;
        RecoveryStartedAt = DateTimeOffset.Now;
        recoverySw.Restart();
        recoveryFailureSignature = null;
        repeatedRecoveryFailures = 0;
    }

    private void MaintainConnection()
    {
        ReportTrace("starting connection maintenance thread.", TraceFlags.Detail);
        try
        {
            while (recoveryActive)
            {
                var delay = ConnectionState == SerialConnectionState.Unavailable ? RecoveryPolicy.RetryInterval : AvailabilityPollInterval;
                if (delay <= TimeSpan.Zero) { ReportError("recovery stopped: RetryInterval must be greater than zero."); recoveryActive = false; break; }
                recoverySignal.WaitOne(delay);
                if (!recoveryActive) break;

                AcquisitionAttempt? attempt = null;
                TransportSession? observed = null;
                lock (lifecycleLock)
                {
                    if (disposed || !ConnectionRequested) break;
                    retiredSessions.RemoveWhere(s => s.RetirementComplete);
                    if (ConnectionState == SerialConnectionState.Connected)
                        observed = port;
                    else if (ConnectionState == SerialConnectionState.Unavailable)
                    {
                        SerialRecoveryPolicy policy;
                        try
                        {
                            policy = RecoveryPolicy;
                            if (!policy.AllowsAttempt(RecoveryAttempts, recoverySw.Elapsed))
                            {
                                ReportTrace($"automatic recovery stopped after {RecoveryAttempts} attempt{(RecoveryAttempts == 1 ? "" : "s")} and {recoverySw.Elapsed.TotalSeconds:0.0} s; connection remains requested and unavailable.");
                                recoveryActive = false;
                                break;
                            }
                        }
                        catch (Exception e) { ReportError($"recovery policy invalid: {e.Message}"); recoveryActive = false; break; }
                        attempt = StartAcquisition(true);
                    }
                }
                if (observed is not null) CheckConnection(observed);
                attempt?.Completion.Wait();
            }
        }
        catch (ObjectDisposedException) when (disposed) { }
        catch (Exception e) { ReportError($"connection maintenance exception: {e}"); }
        finally { ReportTrace("ending connection maintenance thread.", TraceFlags.Detail); }
    }

    private void CheckConnection(TransportSession observed)
    {
        // Never hold the lifecycle lock across an external status query. Revalidate identity
        // before applying the observation; a disconnect/replacement may have won the race.
        var unavailable = observed.IsQuarantined;
        SerialSignalState? signals = null;
        if (!unavailable)
        {
            var status = observed.GetAvailability(out var available);
            if (status == TransportSession.OperationResult.Succeeded)
            {
                unavailable = !available;
                if (available)
                {
                    status = observed.GetOpen(out var open);
                    if (status == TransportSession.OperationResult.Succeeded)
                    {
                        unavailable = !open;
                        if (open)
                        {
                            var changes = observed.TakePinChanges();
                            if (changes != 0)
                            {
                                ReportTrace($"pin changed: {changes}", TraceFlags.Detail | TraceFlags.Noisy);
                                if (TryReadSignals(observed, (changes & SerialPinChange.Ring) != 0, out var state))
                                    signals = state;
                            }
                        }
                    }
                }
            }
            if (status == TransportSession.OperationResult.Failed && ReferenceEquals(port, observed))
                ReportError($"transport status query {status}: {observed.LastFailure?.Message}");
            unavailable |= observed.IsQuarantined;
        }

        lock (lifecycleLock)
        {
            if (disposed || !ConnectionRequested || !ReferenceEquals(port, observed) ||
                ConnectionState != SerialConnectionState.Connected) return;
            if (unavailable || observed.IsQuarantined) HandleTransportUnavailable();
            else if (signals is { } state) PublishSignalState(state);
        }
    }

    private void HandleTransportUnavailable()
    {
        ReportTrace("transport unavailable; preserving connection request and releasing transport.");
        StopWorkersAndReleaseTransport();
        lastSignalState = null;
        ConnectionState = SerialConnectionState.Unavailable;
        BeginRecoveryPeriod();
        Dispatch(Disconnecting, nameof(Disconnecting));
    }

    private void RecordRecoveryFailure(Exception e)
    {
        var signature = $"{e.GetType().FullName}: {e.Message}";
        if (!StringComparer.Ordinal.Equals(signature, recoveryFailureSignature))
        {
            recoveryFailureSignature = signature; repeatedRecoveryFailures = 1;
            ReportError($"recovery attempt {RecoveryAttempts} failed: {signature}"); return;
        }
        repeatedRecoveryFailures++;
        if (repeatedRecoveryFailures <= 3) ReportError($"recovery attempt {RecoveryAttempts} failed: {signature}");
        else if (repeatedRecoveryFailures == 4) ReportError("continuing recovery attempts despite 4 identical failures; further identical failures will be suppressed until the result changes.");
    }

    private void CreateCommsSession()
    {
        var current = port!;
        txSession = new TxSession(current, protocolSettings);
        lastSignalState = null;
        rxSw.Reset();
        var receivedSettings = new ConcurrentQueue<SerialProtocolSettings>();
        bool IsCurrent() => ReferenceEquals(port, current) && !current.IsQuarantined;
        receivePipeline = new SerialMessagePipeline(
            current, protocolSettings.CreateMessageDecoder(),
            message => { if (IsCurrent()) HandleDecodedMessage(message, receivedSettings); },
            () => TimeSpan.FromMilliseconds(Math.Max(1, MaximumMillisecondsSilenceInMessage)),
            e => { if (IsCurrent()) ReportError($"receive exception: {e}"); },
            e => { if (IsCurrent()) ReportError($"receive consumer exception: {e}"); },
            bytes => { if (IsCurrent()) OnBytesAcquired(bytes); },
            _ => { if (IsCurrent()) receivedSettings.Enqueue(protocolSettings); });
    }

    private Thread StartThread(ThreadStart action, string role)
    {
        var thread = new Thread(action) { Name = $"SerialChannel {instanceNumber} {role}", IsBackground = true };
        thread.Start(); return thread;
    }

    private bool StopWorkersAndReleaseTransport()
    {
        active = false;
        var session = txSession;
        txSession = null;
        session?.Stop();

        var pipeline = receivePipeline;
        receivePipeline = null;
        pipeline?.RequestStop();

        var p = port;
        port = null;
        var success = true;
        if (p is not null)
        {
            try { p.DataReceived -= RxDetected; }
            catch (Exception e) { success = false; ReportError($"DataReceived unsubscribe exception: {e}"); }
            try { p.PinChanged -= PinChanged; }
            catch (Exception e) { success = false; ReportError($"PinChanged unsubscribe exception: {e}"); }
            TrackRetired(p);
            try
            {
                if (p.Shutdown(TimeSpan.FromSeconds(5), ReportError) != TransportSession.OperationResult.Succeeded)
                    success = false;
            }
            finally { p.FinishRetirement(); }
        }

        if (pipeline is not null && !pipeline.WaitForReceiveExit(WorkerJoinTimeout))
        {
            success = false;
            ReportError($"receive worker did not stop within {WorkerJoinTimeout.TotalMilliseconds:0} ms; abandoning isolated old pipeline.");
        }

        if (session is not null)
        {
            var joined = JoinWorker(session.Thread, WorkerJoinTimeout);
            if (!joined)
            {
                success = false;
                ReportError($"transmit worker did not stop within {WorkerJoinTimeout.TotalMilliseconds:0} ms; abandoning isolated old session.");
            }
        }
        lock (protocolLock) pendingProtocolSettings = null;
        return success;
    }

    private static void JoinWorker(Thread? thread) { if (thread is not null && thread != Thread.CurrentThread && thread.IsAlive) thread.Join(); }
    private static bool JoinWorker(Thread? thread, TimeSpan timeout) => thread is null || thread == Thread.CurrentThread || !thread.IsAlive || thread.Join(timeout);
    private bool WorkersAlive => txSession?.Thread?.IsAlive == true || receivePipeline is not null;

    private void Transmit(TxSession session)
    {
        ReportTrace("starting Transmit thread.", TraceFlags.Detail);
        try
        {
            byte[] tx = [];
            var offset = 0;
            var millisecondsBetweenMessages = -1;
            var millisecondsBetweenBytes = -1;
            session.Stopwatch.Restart();
            WaitHandle[] idleWaits = [session.Transport.QuarantineSignal, session.Signal, session.StopSignal];
            WaitHandle[] pacingWaits = [session.Transport.QuarantineSignal, session.StopSignal];
            while (session.Active && !session.Transport.IsQuarantined)
            {
                if (offset < tx.Length)
                {
                    try
                    {
                        if (millisecondsBetweenBytes < 0)
                        {
                            if (session.Stopwatch.Elapsed.TotalMilliseconds >= millisecondsBetweenMessages)
                            {
                                var status = session.Transport.WriteBytes(tx, 0, tx.Length);
                                if (status != TransportSession.OperationResult.Succeeded)
                                {
                                    if (!session.Active || session.Transport.IsQuarantined) break;
                                    throw new IOException($"transmit operation {status}: {session.Transport.LastFailure?.Message}");
                                }
                                if (!session.Active || session.Transport.IsQuarantined) break;
                                session.Stopwatch.Restart(); offset = tx.Length;
                                Telemetry.RecordMessageTransmitted();
                                ReportTrace($"Transmit: {BinaryDataFormatter.ToHexBytes(tx)}");
                            }
                            else WaitHandle.WaitAny(pacingWaits, 1);
                        }
                        else if (session.Stopwatch.Elapsed.TotalMilliseconds >= millisecondsBetweenBytes)
                        {
                            ReportTrace($"Transmit byte ({session.Stopwatch.Elapsed.TotalMilliseconds:0} ms since last): {tx[offset]:X2}", TraceFlags.Detail);
                            var status = session.Transport.WriteBytes(tx, offset, 1);
                            if (status != TransportSession.OperationResult.Succeeded)
                            {
                                if (!session.Active || session.Transport.IsQuarantined) break;
                                throw new IOException($"transmit operation {status}: {session.Transport.LastFailure?.Message}");
                            }
                            offset++;
                            if (!session.Active || session.Transport.IsQuarantined) break;
                            session.Stopwatch.Restart();
                            if (offset == tx.Length)
                            {
                                Telemetry.RecordMessageTransmitted();
                                ReportTrace($"Transmit: {BinaryDataFormatter.ToHexBytes(tx)}");
                            }
                        }
                        else WaitHandle.WaitAny(pacingWaits, 1);
                    }
                    catch (Exception e)
                    {
                        if (!session.Active) break;
                        ReportError($"transmit exception: {e}");
                        WaitHandle.WaitAny(pacingWaits, Math.Max(20, millisecondsBetweenMessages));
                    }
                }
                else
                {
                    session.SetTransmitting(false);
                    if (session.Queue.TryDequeue(out var command))
                    {
                        millisecondsBetweenMessages = MillisecondsBetweenMessages;
                        millisecondsBetweenBytes = MillisecondsBetweenBytes;
                        offset = 0;
                        var settings = session.ProtocolSettings;
                        tx = settings.EncodeFrame(command);
                        session.SetTransmitting(true);
                    }
                    else WaitHandle.WaitAny(idleWaits, 1000);
                }
            }
        }
        catch (Exception e) { if (session.Active) ReportError($"fatal Transmit exception: {e}"); }
        finally
        {
            session.SetTransmitting(false);
            session.Stop();
            session.Dispose();
            ReportTrace("ending Transmit thread.", TraceFlags.Detail);
        }
    }

    private void OnBytesAcquired(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        Telemetry.RecordBytesReceived(bytes.Length);
        rxSw.Restart();
        ReportTrace($"Acquired: {BinaryDataFormatter.ToHexBytes(bytes.Span)}", TraceFlags.Detail);
    }

    private void HandleDecodedMessage(DecodedMessage message, ConcurrentQueue<SerialProtocolSettings> receivedSettings)
    {
        if (!receivedSettings.TryDequeue(out var settings)) settings = protocolSettings;
        var data = ReceivedDataAdapter.Create(message, settings);
        Telemetry.RecordMessageReceived();
        if (settings.HasCheckCode && !message.CheckValid)
        {
            Telemetry.RecordCheckFailure();

            var checkCode = data.ReceivedCheckCode?.ToString($"X{data.CheckBytes.Length * 2}") ?? "n/a";
            ReportError(
                $"Receive check failed: " +
                $"wire bytes {BinaryDataFormatter.ToHexBytes(data.WireBytes.Span)}, " +
                $"check bytes {BinaryDataFormatter.ToHexBytes(data.CheckBytes.Span)}, " +
                $"received {checkCode}, " +
                $"residue {data.CalculatedResidue:X4}, " +
                $"expected {data.ExpectedResidue:X4}");
            
            if (settings.SuppressInvalidMessages) return;
        }
        ReportTrace($"Receive message: {BinaryDataFormatter.ToEscapedText(data.PayloadBytes.Span)}");
        DispatchData(data);
    }

    private void ApplyStagedProtocolSettings(TransportSession? current, SerialProtocolSettings settings)
    {
        lock (protocolLock)
        {
            if (!ReferenceEquals(port, current) || current?.IsQuarantined == true || pendingProtocolSettings != settings) return;
            ApplyProtocolSettings(settings); pendingProtocolSettings = null;
        }
        ReportTrace("applied staged protocol settings at message boundary.", TraceFlags.Detail);
    }
    private void ApplyProtocolSettings(SerialProtocolSettings settings)
    {
        protocolSettings = settings;
        txSession?.SetProtocolSettings(settings);
    }

    internal ReceivedData DecodeSilenceFramedMessage(ReadOnlySpan<byte> wireBytes)
    {
        var settings = protocolSettings;
        var decoder = settings.CreateMessageDecoder();
        DecodedMessage? decoded = null;
        decoder.Consume(wireBytes, m => decoded = m); decoder.SilenceElapsed(m => decoded = m);
        return ReceivedDataAdapter.Create(decoded ?? throw new InvalidOperationException("Silence decoder produced no message."), settings);
    }

    private void RxDetected(object sender, SerialDataReceivedEventArgs e)
    {
        if (!ReferenceEquals(sender, port)) return;
        Telemetry.RecordReceiveNotification();
        try { receivePipeline?.SignalDataAvailable(); } catch (ObjectDisposedException) when (!active) { }
    }
    private void PinChanged(object sender, SerialPinChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, port)) return;
        // The session records the notification; native callback threads must not wait for
        // a lane which could itself be blocked inside a driver callback.
        try { recoverySignal.Set(); } catch (ObjectDisposedException) { }
    }

    private static bool TryReadSignals(TransportSession p, bool ring, out SerialSignalState state)
    {
        state = default;
        if (p.GetRts(out var rts) != TransportSession.OperationResult.Succeeded ||
            p.GetCts(out var cts) != TransportSession.OperationResult.Succeeded ||
            p.GetDtr(out var dtr) != TransportSession.OperationResult.Succeeded ||
            p.GetDsr(out var dsr) != TransportSession.OperationResult.Succeeded ||
            p.GetDcd(out var dcd) != TransportSession.OperationResult.Succeeded) return false;
        state = new SerialSignalState(rts, cts, dtr, dsr, dcd, ring);
        return true;
    }

    // Only publish a snapshot after the current session has been checked under lifecycleLock.
    private void PublishSignalState(SerialSignalState state, bool force = false)
    {
        if (!force && lastSignalState == state) return;
        lastSignalState = state;
        ReportTrace($"signals: {state}", TraceFlags.Detail | TraceFlags.Noisy);
        var handlers = SignalsChanged; if (handlers is null) return;
        QueueNotification(() =>
        {
            foreach (Action<SerialSignalState> handler in handlers.GetInvocationList())
                try { handler(state); } catch (Exception e) { ReportTrace($"SignalsChanged subscriber exception: {e}", TraceFlags.Detail); }
        });
    }
    private void DispatchData(ReceivedData data)
    {
        var handlers = DataReceived; if (handlers is null) return;
        foreach (Action<ReceivedData> handler in handlers.GetInvocationList())
            try { handler(data); } catch (Exception e) { ReportTrace($"DataReceived subscriber exception: {e}", TraceFlags.Detail); }
    }
    private void Dispatch(EventHandler? handlers, string name)
    {
        if (handlers is null) return;
        QueueNotification(() =>
        {
            foreach (EventHandler handler in handlers.GetInvocationList())
                try { handler(this, EventArgs.Empty); } catch (Exception e) { ReportTrace($"{name} subscriber exception: {e}", TraceFlags.Detail); }
        });
    }
    private void ReportTrace(string message, TraceFlags flags = TraceFlags.None)
    {
        var handlers = Trace; if (handlers is null) return;
        var entry = $"SerialChannel @{PortSettings.PortName} {message}";
        QueueNotification(() =>
        {
            foreach (Action<string, TraceFlags> handler in handlers.GetInvocationList()) try { handler(entry, flags); } catch { }
        });
    }
    private void ReportError(string message)
    {
        var handlers = Error; if (handlers is null) return;
        var entry = $"SerialChannel @{PortSettings.PortName} ERROR: {message}";
        QueueError(handlers, entry);
    }

    private void QueueError(Action<string> handlers, string entry)
    {
        QueueNotification(() =>
        {
            foreach (Action<string> handler in handlers.GetInvocationList()) try { handler(entry); } catch { }
        });
    }

    // TryWrite cannot run a reader continuation inline. After disposal, new notifications are ignored.
    private void QueueNotification(Action delivery) => notifications.Writer.TryWrite(delivery);

    private static async Task DeliverNotifications(ChannelReader<Action> reader)
    {
        await foreach (var delivery in reader.ReadAllAsync().ConfigureAwait(false))
            try { delivery(); } catch { /* Diagnostic delivery must not terminate the dispatcher. */ }
    }

    private void ThrowIfDisposed() { if (disposed) throw new ObjectDisposedException(nameof(SerialChannel)); }

    /// <summary>Alias for <see cref="Disconnect"/> retained for callers that use close terminology.</summary>
    public void Close() => Disconnect();

    /// <summary>Permanently ends connection intent and releases channel-owned resources.</summary>
    /// <remarks>
    /// Disposal is idempotent. It does not wait for consumer callbacks. Already queued lifecycle, signal and
    /// diagnostic notifications may still be delivered after disposal; no new ones are admitted.
    /// Disposal does not wait indefinitely for an uninterruptible old transmit worker; session isolation prevents
    /// abandoned work from contaminating a later transport session.
    /// Operations that require a live channel throw <see cref="ObjectDisposedException"/> after disposal.
    /// </remarks>
    public void Dispose()
    {
        Thread? maintenance;
        lock (lifecycleLock)
        {
            if (disposed) return;
            ConnectionRequested = false;
            AbandonAcquisition();
            maintenance = StopConnectionMaintenance();
        }
        JoinWorker(maintenance);

        lock (lifecycleLock)
        {
            if (disposed) return;
            if (ConnectionState == SerialConnectionState.Connected) Dispatch(Disconnecting, nameof(Disconnecting));
            ConnectionState = SerialConnectionState.Disconnecting;
            StopWorkersAndReleaseTransport(); lastSignalState = null; disposed = true;
            ConnectionState = SerialConnectionState.Disposed;
            retiredSessions.Clear(); // No further acquisition is possible on this channel.
            recoverySignal.Dispose();
            notifications.Writer.TryComplete();
        }
    }
}
