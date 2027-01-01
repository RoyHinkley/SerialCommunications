using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Ports;
using System.Threading.Channels;
using SerialCommunications.Serial.Protocol;

namespace SerialCommunications.Serial;

/// <summary>Snapshot of serial modem/control signal state.</summary>
/// <param name="Rts">Request-to-send output state, or null when hardware handshaking owns RTS and its state cannot be queried.</param>
/// <param name="Cts">Clear-to-send input state.</param>
/// <param name="Dtr">Data-terminal-ready output state.</param>
/// <param name="Dsr">Data-set-ready input state.</param>
/// <param name="Dcd">Carrier-detect input state.</param>
/// <param name="Ring">Whether the triggering pin notification was a ring indication.</param>
public readonly record struct SerialSignalState(bool? Rts, bool Cts, bool Dtr, bool Dsr, bool Dcd, bool Ring)
{
    public override string ToString() => $"RTS={(Rts.HasValue ? (Rts.Value ? "1" : "0") : "?")} CTS={(Cts ? 1 : 0)} DTR={(Dtr ? 1 : 0)} DSR={(Dsr ? 1 : 0)} DCD={(Dcd ? 1 : 0)} RI={(Ring ? 1 : 0)}";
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
    private static readonly TimeSpan TransportShutdownTimeout = TimeSpan.FromSeconds(5);
    // Transport shutdown, two worker joins, and a small coordination margin.
    private static readonly TimeSpan RetirementWaitTimeout = TimeSpan.FromSeconds(6);
    private static long instanceCount;

    /// <summary>Port settings used for subsequent acquisitions.</summary>
    public SerialPortSettings PortSettings { get; set; }

    /// <summary>Minimum delay in milliseconds from the preceding write return to the first write of the next message; independent of byte pacing. -1 disables message-level pacing.</summary>
    public int MillisecondsBetweenMessages { get; set; } = -1;

    /// <summary>Minimum delay in milliseconds between transmitted bytes; -1 writes each frame in one operation.</summary>
    public int MillisecondsBetweenBytes { get; set; } = -1;

    /// <summary>Receive silence interval in milliseconds; values below one are treated as one.</summary>
    /// <remarks>
    /// This interval measures host-side receive acquisition gaps, not physical UART character gaps.
    /// USB serial bridges, driver buffering, notification latency and OS scheduling can produce
    /// acquisition gaps much longer than wire gaps. Choose a value conservatively for the actual
    /// hardware, software and protocol. With silence-delimited framing, it must also be short
    /// enough to distinguish successive messages. Explicit suffix framing can complete a message
    /// without waiting for this timeout. The default is not a universal safe value.
    /// </remarks>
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

    /// <summary>Structured operational and diagnostic trace stream, separate from <see cref="Error"/>.</summary>
    /// <remarks>Receive-message observations preserve the full recognized wire frame and are admitted at decoding,
    /// independently of consumer delivery. A trace does not imply that a DataReceived subscriber has run.</remarks>
    public event Action<TraceRecord>? Trace;

    /// <summary>Separate notification of communications-layer errors and rejected operations reported as errors.</summary>
    /// <remarks>Error messages are not duplicated in <see cref="Trace"/>. Subscribe to both for the complete diagnostic record.
    /// Framing and check failures are admitted at decoding even when the candidate is suppressed from DataReceived.</remarks>
    public event Action<TraceRecord>? Error;

    /// <summary>Elapsed milliseconds since the current transmit session's last returned write attempt or session start.</summary>
    public double MillisecondsSinceLastTx => txSession?.Stopwatch.Elapsed.TotalMilliseconds ?? 0;

    /// <summary>Elapsed milliseconds since bytes were last acquired; zero until the receive stopwatch has run.</summary>
    public double MillisecondsSinceLastRx => rxSw.Elapsed.TotalMilliseconds;

    /// <summary>Whether the caller currently intends this channel to remain connected.</summary>
    public bool ConnectionRequested { get => connectionRequested; private set => connectionRequested = value; }

    /// <summary>Current transport lifecycle state, independent of communications health.</summary>
    public SerialConnectionState ConnectionState { get => connectionState; private set => connectionState = value; }

    /// <summary>Whether automatic recovery is actively retrying an unavailable requested connection.</summary>
    public bool RecoveryActive => maintenance?.Active == true && !capacityExhausted && ConnectionRequested && ConnectionState == SerialConnectionState.Unavailable;

    /// <summary>Attempts made in the current recovery period; reset when a new period begins.</summary>
    public int RecoveryAttempts { get; private set; }

    /// <summary>Wall-clock start of the current recovery period, or null before any recovery period has begun.</summary>
    public DateTimeOffset? RecoveryStartedAt { get; private set; }

    /// <summary>Whether the channel currently owns a usable session according to the latest connection observations.</summary>
    /// <remarks>Non-blocking managed observation; actual endpoint availability and open state are checked by maintenance.</remarks>
    public bool Ready => port is { } current && IsReady(current);

    private bool IsReady(TransportSession current) =>
        ConnectionState == SerialConnectionState.Connected &&
        current.CurrentPhase == TransportSession.Phase.Mediation && !current.IsQuarantined &&
        ReferenceEquals(current, port);

    /// <summary>Whether the active, non-quarantined transmit session has accepted commands not yet completed, including framing and pacing.</summary>
    public bool HaveWork => txSession?.HaveWork == true;

    /// <summary>Whether the channel is ready and has transmit work.</summary>
    public bool Busy => txSession is { } session && session.HaveWork && IsReady(session.Transport);

    /// <summary>Whether the channel is not busy; this may be true while disconnected.</summary>
    public bool Idle => !Busy;

    /// <summary>Whether the channel is ready and has no transmit work.</summary>
    public bool Free => txSession is { } session && !session.HaveWork && IsReady(session.Transport);

    /// <summary>Protocol snapshot currently used for new transmit frames and receive decoding.</summary>
    public SerialProtocolSettings ProtocolSettings => protocolSettings;

    /// <summary>Protocol snapshot staged to take effect at the next safe receive-message boundary, if any.</summary>
    public SerialProtocolSettings? PendingProtocolSettings => pendingProtocolSettings;

    private readonly long instanceNumber = Interlocked.Increment(ref instanceCount);
    private readonly ISerialTransportFactory transportFactory;
    private readonly TransportSession.AcquisitionTimeouts? acquisitionTimeouts;
    private readonly TransportSession.MediationTimeouts? mediationTimeouts;
    // Internal fault-injection hook, invoked immediately before starting a communications worker.
    private readonly Action<Thread>? beforeWorkerStart;
    private readonly HashSet<TransportSession> retiredSessions = [];
    private int maximumOutstandingAbandonedSessions = 1;
    private volatile bool capacityExhausted;
    private readonly object lifecycleLock = new();
    /// <summary>Completes when the shared lifecycle, signal and diagnostic dispatcher has finished
    /// delivering all notifications admitted before permanent disposal.</summary>
    /// <remarks>Dispose does not wait for this task. A blocked subscriber may prevent completion;
    /// consumers that need orderly journal closure should wait with their own finite timeout.
    /// Does not include the independent receive-data dispatcher or late abandoned native work.</remarks>
    public Task NotificationDeliveryCompleted { get; }

    private readonly Channel<Action> notifications = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions
    {
        SingleReader = true,
        AllowSynchronousContinuations = false
    });
    private volatile TransportSession? port;
    private volatile SerialConnectionState connectionState = SerialConnectionState.Disconnected;
    private volatile SerialMessagePipeline? receivePipeline;
    private volatile bool disposed;
    private volatile bool connectionRequested;
    private volatile TxSession? txSession;
    private AcquisitionAttempt? acquisitionAttempt;
    private volatile MaintenanceCycle? maintenance;
    private RetiringSession? retirement;
    private readonly Stopwatch rxSw = new(), recoverySw = new();
    private SerialSignalState? lastSignalState;
    private volatile SerialProtocolSettings protocolSettings = SerialProtocolSettings.None();
    private volatile SerialProtocolSettings? pendingProtocolSettings;
    private string? recoveryFailureSignature;
    private int repeatedRecoveryFailures;

    internal sealed class TxSession(TransportSession transport, SerialProtocolSettings protocolSettings,
        Action<TraceObservation, TraceFlags>? reportTrace = null) : IDisposable
    {
        private readonly object gate = new();
        private readonly record struct PendingCommand(byte[] Payload, TaskCompletionSource<TransmissionResult>? Completion);
        private Queue<PendingCommand>? queue = new();
        // Keep only tracked completions separately, so stop drops the entire payload queue without
        // retaining or traversing it on the lifecycle/quarantine path.
        private HashSet<TaskCompletionSource<TransmissionResult>>? queuedCompletions;
        private PendingCommand? inProgress;
        private bool writeRequested;
        private int active = 1;
        // Counts queued commands plus the one owned by the transmit worker. Dequeue does not change it.
        private int outstanding;
        private readonly ManualResetEvent idleSignal = new(true);
        private int idleWaiters;
        private bool workerExited;
        private SerialProtocolSettings protocolSettings = protocolSettings;
        public TransportSession Transport { get; } = transport;
        public SerialProtocolSettings ProtocolSettings => Volatile.Read(ref protocolSettings);
        public AutoResetEvent Signal { get; } = new(false);
        public ManualResetEvent StopSignal { get; } = new(false);
        public Stopwatch Stopwatch { get; } = new();
        public Thread? Thread { get; set; }
        public bool Active => Volatile.Read(ref active) != 0;
        public bool HaveWork => Active && !Transport.IsQuarantined && Volatile.Read(ref outstanding) != 0;
        public void SetProtocolSettings(SerialProtocolSettings value) => Volatile.Write(ref protocolSettings, value);

        public bool TryEnqueue(byte[] command, TaskCompletionSource<TransmissionResult>? completion = null,
            CommandTrace? admissionTrace = null)
        {
            lock (gate)
            {
                if (queue is null || Transport.IsQuarantined) return false;
                queue.Enqueue(new PendingCommand(command, completion));
                if (completion is not null) (queuedCompletions ??= []).Add(completion);
                idleSignal.Reset();
                Volatile.Write(ref outstanding, outstanding + 1);
                // This internal reporter only queues a notification; no subscriber runs under gate.
                // Queue admission evidence before the worker can take this command.
                if (admissionTrace is not null) reportTrace?.Invoke(admissionTrace, TraceFlags.Detail);
                Signal.Set();
                return true;
            }
        }

        public byte[]? TakeNext()
        {
            lock (gate)
            {
                if (queue is null || Transport.IsQuarantined || !queue.TryDequeue(out var command)) return null;
                Debug.Assert(inProgress is null);
                inProgress = command;
                writeRequested = false;
                if (command.Completion is not null) queuedCompletions!.Remove(command.Completion);
                return command.Payload;
            }
        }

        // Serialize write authorization with stop. A stopped command reported as not requested
        // cannot subsequently authorize a write. Authorization does not prove a native invocation.
        public bool TryBeginWrite()
        {
            lock (gate)
            {
                if (queue is null || inProgress is null || Transport.IsQuarantined) return false;
                writeRequested = true;
                return true;
            }
        }

        public TransmissionResult? CompleteCommand(TransmissionStatus status, Exception? failure = null,
            SerialChannelTelemetry? telemetry = null, Action<TransmissionResult>? reportOutcome = null)
        {
            TaskCompletionSource<TransmissionResult>? completion;
            TransmissionResult result;
            lock (gate)
            {
                if (inProgress is not { } command) return null; // Stop already owns the terminal outcome.
                Debug.Assert(queue is not null && outstanding > 0);
                if (Transport.IsQuarantined) status = TransmissionStatus.Quarantined;
                result = new(status, writeRequested, status == TransmissionStatus.Failed ? failure : null);
                completion = command.Completion;
                inProgress = null;
                writeRequested = false;
                // Count a successful terminal outcome before exposing idle to observers.
                if (status == TransmissionStatus.Written) telemetry?.RecordMessageTransmitted();
                reportOutcome?.Invoke(result);
                Volatile.Write(ref outstanding, outstanding - 1);
                if (outstanding == 0) idleSignal.Set();
            }
            PublishOutcome(completion, result);
            return result;
        }

        // A consumer may supply a custom continuation scheduler/context. Complete on the pool,
        // never on a communications worker or while its locks are held, independently of event delivery.
        private static void PublishOutcome(TaskCompletionSource<TransmissionResult>? completion, TransmissionResult result)
        {
            if (completion is null) return;
            ThreadPool.UnsafeQueueUserWorkItem(static item => { item.Completion.TrySetResult(item.Result); },
                (Completion: completion, Result: result), preferLocal: false);
        }

        public void WaitForIdle()
        {
            lock (gate)
            {
                if (!HaveWork) return;
                idleWaiters++;
            }
            try
            {
                WaitHandle[] waits = [Transport.QuarantineSignal, StopSignal, idleSignal];
                while (HaveWork)
                    if (WaitHandle.WaitAny(waits) != 2) return;
            }
            finally
            {
                lock (gate)
                {
                    idleWaiters--;
                    DisposeIfFinished();
                }
            }
        }

        public void Stop()
        {
            HashSet<TaskCompletionSource<TransmissionResult>>? abandoned;
            TaskCompletionSource<TransmissionResult>? activeCompletion;
            TransmissionResult activeResult, queuedResult;
            int queuedCount;
            bool hadActive;
            lock (gate)
            {
                if (!Active) return;
                Volatile.Write(ref active, 0);
                var status = Transport.IsQuarantined ? TransmissionStatus.Quarantined : TransmissionStatus.Abandoned;
                activeResult = new(status, writeRequested);
                queuedResult = new(status, false);
                queuedCount = queue!.Count;
                hadActive = inProgress.HasValue;
                activeCompletion = inProgress?.Completion;
                abandoned = queuedCompletions;
                inProgress = null;
                writeRequested = false;
                queuedCompletions = null;
                queue = null; // Drop payload references without walking the queue under a lifecycle lock.
                Volatile.Write(ref outstanding, 0);
                StopSignal.Set();
                Signal.Set();

                // Aggregate the loss without retaining or walking the payload queue during retirement.
                if (queuedCount != 0 || hadActive)
                    reportTrace?.Invoke(new AbandonedCommandsTrace(activeResult.Status, queuedCount, hadActive,
                        activeResult.WriteRequested), TraceFlags.None);
            }

            PublishOutcome(activeCompletion, activeResult);
            if (abandoned is { Count: > 0 })
                ThreadPool.UnsafeQueueUserWorkItem(static item =>
                {
                    foreach (var completion in item.Completions) PublishOutcome(completion, item.Result);
                }, (Completions: abandoned, Result: queuedResult), preferLocal: false);
        }

        // The worker and registered idle waiters share these handles. No new waiter or producer
        // can enter after Stop, and the last participant releases the handles.
        private void DisposeIfFinished()
        {
            if (!workerExited || idleWaiters != 0) return;
            Signal.Dispose();
            StopSignal.Dispose();
            idleSignal.Dispose();
        }

        public void Dispose()
        {
            Stop();
            lock (gate)
            {
                if (workerExited) return;
                workerExited = true;
                DisposeIfFinished();
            }
        }
    }

    // Each maintenance worker owns its signal and stop flag. A late exit cannot stop or wake its successor.
    private sealed class MaintenanceCycle : IDisposable
    {
        private volatile bool active = true;
        public bool Active => active;
        public AutoResetEvent Signal { get; } = new(false);
        public void Wake() { try { Signal.Set(); } catch (ObjectDisposedException) { } }
        public void Stop() { active = false; Wake(); }
        public void Dispose() { active = false; Signal.Dispose(); }
    }

    // One retirement coordinator owns the detached resources. Other teardown callers observe its result.
    private sealed class RetiringSession(TransportSession transport, TxSession? transmit, SerialMessagePipeline? receive)
    {
        public TransportSession Transport { get; } = transport;
        public TxSession? Transmit { get; } = transmit;
        public SerialMessagePipeline? Receive { get; } = receive;
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class AcquisitionAttempt(TransportSession transport, bool recovery)
    {
        private int abandoned;
        public TransportSession Transport { get; } = transport;
        public bool Recovery { get; } = recovery;
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Abandoned => Volatile.Read(ref abandoned) != 0;
        public void Abandon() { Interlocked.Exchange(ref abandoned, 1); Completion.TrySetResult(false); }
        public void Complete(bool wasPublished) => Completion.TrySetResult(wasPublished);
    }

    /// <summary>Creates a channel from serial-port settings using the default protocol and recovery behavior.</summary>
    public SerialChannel(SerialPortSettings portSettings) : this(portSettings, new SerialPortTransportFactory()) { }

    /// <summary>Creates a channel from a complete reusable configuration snapshot.</summary>
    public SerialChannel(SerialChannelConfiguration configuration) : this(configuration, new SerialPortTransportFactory()) { }

    internal SerialChannel(SerialPortSettings portSettings, ISerialTransportFactory transportFactory,
        TransportSession.AcquisitionTimeouts? acquisitionTimeouts = null,
        TransportSession.MediationTimeouts? mediationTimeouts = null,
        Action<Thread>? beforeWorkerStart = null)
    {
        PortSettings = portSettings ?? throw new ArgumentNullException(nameof(portSettings));
        this.transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
        this.acquisitionTimeouts = acquisitionTimeouts;
        this.mediationTimeouts = mediationTimeouts;
        this.beforeWorkerStart = beforeWorkerStart;
        var reader = notifications.Reader;
        NotificationDeliveryCompleted = Task.Run(() => DeliverNotifications(reader));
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
    /// <returns>True if this command was admitted to the captured, ready transmit session; false for an empty payload or if that session is unavailable or has stopped.</returns>
    /// <remarks>Unlike a readiness hint, false means the command was not queued and will not be sent later by the channel.
    /// Admission is not proof of delivery. A returned write failure abandons the entire command without retry and reports an error;
    /// delivery may be partial or otherwise indeterminate. Later queued commands may proceed in a healthy session. Outstanding commands
    /// are abandoned on retirement, not carried over to a replacement session. Any retry policy belongs to the consumer.</remarks>
    public bool Command(ReadOnlySpan<byte> command) => TrySubmitCommand(command, null);

    /// <summary>Submits one command and returns a task for its individual communications-layer outcome.</summary>
    /// <remarks>
    /// Uses the same admission, framing and pacing rules as <see cref="Command"/>; the payload is copied before returning.
    /// Ordinary operational failures and rejection are outcomes, not faulted tasks. As with <see cref="Command"/>, calling
    /// after disposal throws. Retirement or quarantine settles all accepted submissions, including queued commands,
    /// without waiting for an outstanding native write. Task continuations are independent of serial workers and event delivery.
    /// Result tasks may complete out of order or after <see cref="WaitForIdle"/> returns; neither indicates instrument acknowledgement.
    /// Cancelling a wait for this task does not cancel the submitted command.
    /// </remarks>
    public Task<TransmissionResult> CommandAsync(ReadOnlySpan<byte> command)
    {
        var completion = new TaskCompletionSource<TransmissionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TrySubmitCommand(command, completion))
            return Task.FromResult(new TransmissionResult(TransmissionStatus.Rejected, false));
        return completion.Task;
    }

    private bool TrySubmitCommand(ReadOnlySpan<byte> command, TaskCompletionSource<TransmissionResult>? completion)
    {
        ThrowIfDisposed();
        var session = txSession;
        var endpoint = session?.Transport.EndpointName ?? PortSettings.PortName;
        var diagnosticPayload = Trace is null ? null : command.ToArray();
        string reason;
        if (command.IsEmpty) reason = "empty payload";
        else if (session is null || !session.Active || !IsReady(session.Transport)) reason = "no ready transmit session";
        else if (session.TryEnqueue(command.ToArray(), completion,
            diagnosticPayload is null ? null : new CommandTrace(diagnosticPayload, true))) return true;
        else reason = "transmit session stopped or quarantined";
        if (diagnosticPayload is not null)
            ReportTrace(new CommandTrace(diagnosticPayload, false, reason), TraceFlags.None, endpoint);
        return false;
    }

    /// <summary>Applies protocol settings immediately when safe, otherwise stages them for the next receive-message boundary.</summary>
    /// <remarks>Following bytes in the same transport chunk normally use the replacement after the old decoder completes its buffered message.
    /// If resolving a corrupt PCE frame required lookahead, its unassigned bytes are passed to the new decoder.
    /// A request for an active session does not carry over to a replacement if that session retires before admission.</remarks>
    /// <returns>True if the change was admitted; false if the captured session stopped, was quarantined, or its decoder deadline expired.</returns>
    public bool StageProtocolSettings(SerialProtocolSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        SerialMessagePipeline? pipeline;
        TransportSession? current;
        lock (lifecycleLock)
        {
            ThrowIfDisposed();
            pipeline = receivePipeline;
            current = port;
            if (pipeline is null || current is null)
            {
                ApplyProtocolSettings(settings);
                pendingProtocolSettings = null;
                ReportTrace(new ProtocolSettingsTrace(settings, ProtocolSettingsStage.Selected), TraceFlags.Detail);
                return true;
            }
            if (current.IsQuarantined) return false;
        }

        // Never acquire the decoder lock while holding lifecycleLock. Both admission and adoption
        // are ordered by the actual decoder, and revalidate the captured session under lifecycleLock.
        var replacement = settings.CreateMessageDecoder();
        try
        {
            return pipeline.StageDecoder(replacement,
                () => ApplyStagedProtocolSettings(current, settings),
                () =>
                {
                    lock (lifecycleLock)
                    {
                        if (!IsCurrentReceive(current) || !ReferenceEquals(receivePipeline, pipeline)) return false;
                        pendingProtocolSettings = settings;
                        ReportTrace(new ProtocolSettingsTrace(settings, ProtocolSettingsStage.Accepted), TraceFlags.Detail, current.EndpointName);
                        return true;
                    }
                });
        }
        catch (ObjectDisposedException) when (!IsCurrentReceive(current)) { return false; }
        catch (TimeoutException) when (current.IsQuarantined) { return false; }
    }

    /// <summary>Requests a connection and waits for the current acquisition attempt to complete.</summary>
    /// <remarks>
    /// A failed initial acquisition leaves connection intent set and automatic recovery may continue.
    /// If maintenance itself cannot start, no acquisition is attempted; an explicit retry is required. Calls made
    /// while already connecting or connected are rejected, reported through <see cref="Error"/>, and return false.
    /// Call <see cref="Disconnect"/> first to abandon an in-progress acquisition intentionally.
    /// Returns false without starting a new attempt during retirement or if outstanding abandoned work exhausts session capacity.
    /// </remarks>
    public bool Connect()
    {
        AcquisitionAttempt? attempt;
        lock (lifecycleLock)
        {
            ThrowIfDisposed();
            if (retirement is not null)
            {
                ReportError(TraceCategory.Connection, "Connect requested while the channel is retiring its previous session.", retirement.Transport.EndpointName);
                return false;
            }
            if (ConnectionState == SerialConnectionState.Connecting || acquisitionAttempt is not null)
            {
                ReportError(TraceCategory.Connection, "Connect requested while the channel is already connecting.", acquisitionAttempt?.Transport.EndpointName);
                return false;
            }
            if (ConnectionState == SerialConnectionState.Connected)
            {
                ReportError(TraceCategory.Connection, "Connect requested while the channel is already connected.", port?.EndpointName);
                return false;
            }
            ConnectionRequested = true;
            // A successful acquisition must have a maintenance owner. Do not start one if
            // we could not establish that owner.
            try { StartConnectionMaintenance(); }
            catch (Exception e)
            {
                BeginRecoveryPeriod();
                ConnectionState = SerialConnectionState.Unavailable;
                ReportError(TraceCategory.Connection, $"connection maintenance startup failed: {e}");
                return false;
            }
            attempt = StartAcquisition(false);
        }
        return attempt?.Completion.Task.GetAwaiter().GetResult() ?? false;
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
        var settings = PortSettings;
        retiredSessions.RemoveWhere(s => s.RetirementComplete);
        var maximum = MaximumOutstandingAbandonedSessions;
        if (retiredSessions.Count > maximum)
        {
            if (!recovery) BeginRecoveryPeriod();
            ConnectionState = SerialConnectionState.Unavailable;
            var report = !capacityExhausted || !recovery;
            capacityExhausted = true;
            if (report)
                ReportError(TraceCategory.Transport, $"acquisition suspended: {retiredSessions.Count} retired sessions with outstanding work exceed the configured tolerance of {maximum}.", settings.PortName);
            return null;
        }
        capacityExhausted = false;
        if (recovery)
        {
            RecoveryAttempts++;
            Telemetry.RecordRecoveryAttempt();
        }
        ConnectionState = SerialConnectionState.Connecting;
        if (!recovery) ReportTrace(TraceCategory.Connection, "connecting...", endpointName: settings.PortName);
        else
            ReportTrace(new RecoveryTrace(TraceRecoveryStage.Attempt, RecoveryAttempts, recoverySw.Elapsed),
                TraceFlags.Detail | (repeatedRecoveryFailures >= 3 ? TraceFlags.Noisy : TraceFlags.None), settings.PortName);
        try
        {
            var attempt = new AcquisitionAttempt(CreateTransportSession(settings), recovery);
            acquisitionAttempt = attempt;
            _ = StartThread(() => AcquireTransport(attempt), "transport_acquisition");
            return attempt;
        }
        catch (Exception e)
        {
            // A coordinator that never started has not admitted any underlying operation.
            if (acquisitionAttempt is { } unstarted)
            {
                unstarted.Transport.StopAdmission();
                unstarted.Transport.FinishRetirement();
                unstarted.Transport.Quarantined -= OnSessionQuarantined;
                unstarted.Complete(false);
            }
            acquisitionAttempt = null;
            ConnectionState = SerialConnectionState.Unavailable;
            if (!recovery) BeginRecoveryPeriod();
            if (recovery) RecordRecoveryFailure(e, settings.PortName);
            else ReportError(new TraceText(TraceCategory.Connection, "Connect failed", e), settings.PortName);
            return null;
        }
    }

    private TransportSession CreateTransportSession(SerialPortSettings settings)
    {
        var session = new TransportSession(transportFactory, settings, acquisitionTimeouts, mediationTimeouts,
            (observation, flags, error) => QueueDiagnostic(error ? Error : Trace, observation, flags, error, settings.PortName),
            () => Trace is not null);
        session.Quarantined += OnSessionQuarantined;
        return session;
    }

    private void OnSessionQuarantined(TransportSession session, string reason)
    {
        // Stop tracked transmit work independently of maintenance or a stalled transmit worker.
        // Do not enter the transmit or lifecycle lock on this quarantine notification path.
        if (txSession is { } transmit && ReferenceEquals(transmit.Transport, session))
            ThreadPool.UnsafeQueueUserWorkItem(static old => old.Stop(), transmit, preferLocal: false);
        // Wake maintenance before queuing the diagnostic. No consumer code runs on this path.
        var cycle = maintenance;
        if (ReferenceEquals(port, session) && ConnectionRequested && !disposed &&
            ConnectionState == SerialConnectionState.Connected)
            cycle?.Wake();
        ReportError(session.QuarantineObservation ?? new TransportQuarantineTrace(reason), session.EndpointName);
    }

    private void AcquireTransport(AcquisitionAttempt attempt)
    {
        Exception? failure = null;
        SerialSignalState? initialSignals = null;
        TxSession? candidateTransmit = null;
        SerialMessagePipeline? candidateReceive = null;
        var published = false;
        var transport = attempt.Transport;
        try
        {
            try
            {
                transport.DataReceived += RxDetected;
                transport.PinChanged += PinChanged;
                var result = transport.Acquire();
                if (result != TransportSession.OperationResult.Succeeded)
                    failure = transport.LastFailure ?? new IOException($"transport acquisition returned {result}.");
                else
                {
                    // Verify open state and sample initial signals without lifecycleLock.
                    // An ordinary modem-query error is not a transport loss.
                    result = transport.GetOpen(out var isOpen, out var verificationFailure);
                    if (result != TransportSession.OperationResult.Succeeded || !isOpen)
                        failure = new IOException($"transport open-state verification returned {result}, open={isOpen}.", verificationFailure);
                    else if (TryReadSignals(transport, false, out var state))
                        initialSignals = state;
                }
            }
            catch (Exception e) { failure = e; }

            lock (lifecycleLock)
            {
                var current = ReferenceEquals(acquisitionAttempt, attempt);
                var mayPublish = current && !attempt.Abandoned && !disposed && ConnectionRequested;
                if (failure is null && mayPublish && !transport.IsQuarantined)
                {
                    try
                    {
                        // Prepare a complete pair of communications workers before publication.
                        // No receive notification or command can reach this candidate yet.
                        var transmit = candidateTransmit = new TxSession(transport, protocolSettings,
                            (observation, flags) => ReportTrace(observation, flags, transport.EndpointName));
                        candidateReceive = CreateReceivePipeline(transport);
                        transmit.Thread = StartThread(() => Transmit(transmit), "transmit");
                    }
                    catch (Exception e) { failure = e; }
                }

                if (failure is null && transport.IsQuarantined)
                    failure = new IOException("transport was quarantined before publication.");

                if (failure is null && mayPublish)
                {
                    pendingProtocolSettings = null;
                    lastSignalState = null;
                    rxSw.Reset();
                    txSession = candidateTransmit!;
                    receivePipeline = candidateReceive!;
                    port = transport;
                    ConnectionState = SerialConnectionState.Connected;
                    acquisitionAttempt = null;
                    published = true; // Ownership passed to the channel; do not release it as a candidate.

                    ReportTrace(new ProtocolSettingsTrace(protocolSettings), TraceFlags.Detail, transport.EndpointName);
                    if (attempt.Recovery)
                    {
                        Telemetry.RecordSuccessfulRecovery();
                        ReportTrace(new RecoveryTrace(TraceRecoveryStage.Recovered, RecoveryAttempts, recoverySw.Elapsed), endpointName: transport.EndpointName);
                        recoveryFailureSignature = null;
                        repeatedRecoveryFailures = 0;
                    }
                    else ReportTrace(TraceCategory.Connection, "connected.", endpointName: transport.EndpointName);
                    if (initialSignals is { } state) PublishSignalState(state, force: true);
                    Dispatch(Connected, nameof(Connected), transport.EndpointName);
                    // A notification after the initial discard but before publication cannot
                    // reach RxDetected. Drain once now even if no further notification arrives.
                    // This is a work signal, not a transport notification for telemetry.
                    candidateReceive!.SignalDataAvailable();
                }
                else
                {
                    if (current) acquisitionAttempt = null;
                    if (failure is not null && mayPublish)
                    {
                        ConnectionState = SerialConnectionState.Unavailable;
                        if (!attempt.Recovery) BeginRecoveryPeriod();
                    }
                    TrackRetired(transport);
                    if (failure is not null && mayPublish)
                    {
                        if (attempt.Recovery) RecordRecoveryFailure(failure, transport.EndpointName);
                        else ReportError(TraceCategory.Connection, $"Connect failed: {failure}", transport.EndpointName);
                    }
                }
            }
        }
        catch (Exception e)
        {
            // Unexpected coordinator failure must not leave an acquisition registered or escape
            // the background thread. A committed publication is owned by normal retirement.
            if (!published)
            {
                lock (lifecycleLock)
                {
                    if (ReferenceEquals(acquisitionAttempt, attempt))
                    {
                        acquisitionAttempt = null;
                        if (!attempt.Abandoned && !disposed && ConnectionRequested)
                        {
                            ConnectionState = SerialConnectionState.Unavailable;
                            if (!attempt.Recovery) BeginRecoveryPeriod();
                        }
                    }
                    TrackRetired(transport);
                }
            }
            ReportError(TraceCategory.Transport, $"acquisition coordinator exception: {e}", transport.EndpointName);
        }
        finally
        {
            try
            {
                if (!published)
                {
                    try { ReleaseSessionResources(transport, candidateTransmit, candidateReceive); }
                    finally
                    {
                        transport.FinishRetirement();
                        transport.Quarantined -= OnSessionQuarantined;
                    }
                }
            }
            finally { attempt.Complete(published); }
        }
    }

    private void AbandonAcquisition()
    {
        var attempt = acquisitionAttempt;
        acquisitionAttempt = null;
        if (attempt is null) return;
        attempt.Transport.AbandonAcquisition();
        ReportTrace(TraceCategory.Connection, "connection acquisition abandoned.", TraceFlags.Detail, attempt.Transport.EndpointName);
        TrackRetired(attempt.Transport);
        attempt.Abandon();
    }

    /// <summary>Clears connection intent, abandons any acquisition, stops recovery, and releases the current transport.</summary>
    /// <remarks>Repeated calls and calls after disposal are harmless. Concurrent teardown callers share the current retirement; new connection attempts are rejected until it finishes or is abandoned.</remarks>
    /// <returns>False only when teardown encountered an error or a worker could not be joined within the bounded teardown interval.</returns>
    public bool Disconnect() => EndConnection(disposing: false);

    private bool EndConnection(bool disposing)
    {
        RetiringSession? retiring;
        var ownsRetirement = false;
        lock (lifecycleLock)
        {
            if (disposed && retirement is null) return true;
            if (disposing) disposed = true; // Reject new work as soon as permanent disposal is requested.
            ConnectionRequested = false;
            var endpoint = port?.EndpointName ?? acquisitionAttempt?.Transport.EndpointName ?? retirement?.Transport.EndpointName ?? PortSettings.PortName;
            AbandonAcquisition();
            StopConnectionMaintenance();

            retiring = retirement;
            if (retiring is null)
            {
                if (port is null)
                {
                    if (!disposed && ConnectionState == SerialConnectionState.Disconnected) return true;
                    if (!disposed) ReportTrace(TraceCategory.Connection, "disconnecting...", endpointName: endpoint);
                    FinishConnectionState(endpoint);
                    return true;
                }
                ReportTrace(TraceCategory.Connection, "disconnecting...", endpointName: port.EndpointName);
                retiring = DetachSession();
                ownsRetirement = true;
            }
        }

        // Do not wait for maintenance to exit or hold lifecycleLock across transport release.
        // A concurrent teardown joins the same retirement result, not a second shutdown.
        if (ownsRetirement) ReleaseRetirement(retiring);
        return WaitForRetirement(retiring);
    }

    /// <summary>Waits for transmit work in the current session to become idle, stop, or be quarantined.</summary>
    /// <remarks>Idle does not imply successful transmission; failed commands are abandoned and reported asynchronously through <see cref="Error"/>.</remarks>
    public void WaitForIdle()
    {
        ThrowIfDisposed();
        txSession?.WaitForIdle();
    }

    private void StartConnectionMaintenance()
    {
        if (maintenance is { Active: true } current) { current.Wake(); return; }
        var cycle = new MaintenanceCycle();
        maintenance = cycle;
        try
        {
            var endpoint = PortSettings.PortName;
            _ = StartThread(() => MaintainConnection(cycle, endpoint), "connection_maintenance");
        }
        catch
        {
            maintenance = null;
            cycle.Dispose();
            throw;
        }
    }

    private void StopConnectionMaintenance()
    {
        capacityExhausted = false;
        var cycle = maintenance;
        maintenance = null;
        cycle?.Stop();
    }

    private void BeginRecoveryPeriod()
    {
        RecoveryAttempts = 0;
        RecoveryStartedAt = DateTimeOffset.Now;
        recoverySw.Restart();
        recoveryFailureSignature = null;
        repeatedRecoveryFailures = 0;
    }

    private void MaintainConnection(MaintenanceCycle cycle, string endpoint)
    {
        ReportTrace(TraceCategory.Worker, "starting connection maintenance thread.", TraceFlags.Detail, endpoint);
        try
        {
            while (cycle.Active)
            {
                var delay = ConnectionState == SerialConnectionState.Unavailable ? RecoveryPolicy.RetryInterval : AvailabilityPollInterval;
                if (delay <= TimeSpan.Zero) { if (cycle.Active) ReportError(TraceCategory.Recovery, "recovery stopped: RetryInterval must be greater than zero."); cycle.Stop(); break; }
                cycle.Signal.WaitOne(delay);
                if (!cycle.Active) break;

                AcquisitionAttempt? attempt = null;
                TransportSession? observed = null;
                lock (lifecycleLock)
                {
                    if (!ReferenceEquals(maintenance, cycle) || !cycle.Active || disposed || !ConnectionRequested) break;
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
                                ReportTrace(new RecoveryTrace(TraceRecoveryStage.Exhausted, RecoveryAttempts, recoverySw.Elapsed));
                                cycle.Stop();
                                break;
                            }
                        }
                        catch (Exception e) { ReportError(TraceCategory.Recovery, $"recovery policy invalid: {e.Message}"); cycle.Stop(); break; }
                        attempt = StartAcquisition(true);
                    }
                }
                if (observed is not null && cycle.Active) CheckConnection(cycle, observed);
                if (attempt is not null) _ = attempt.Completion.Task.GetAwaiter().GetResult();
            }
        }
        catch (Exception e) { if (cycle.Active) ReportError(new TraceText(TraceCategory.Worker, "connection maintenance exception", e), endpoint); }
        finally
        {
            cycle.Dispose();
            ReportTrace(TraceCategory.Worker, "ending connection maintenance thread.", TraceFlags.Detail, endpoint);
        }
    }

    private void CheckConnection(MaintenanceCycle cycle, TransportSession observed)
    {
        // Never hold the lifecycle lock across an external status query. Revalidate identity
        // before applying the observation; a disconnect/replacement may have won the race.
        var unavailable = observed.IsQuarantined;
        var status = TransportSession.OperationResult.Succeeded;
        Exception? failure = null;
        var operation = "availability";
        SerialPinChange changes = 0;
        SerialSignalState? signals = null;
        if (!unavailable)
        {
            status = observed.GetAvailability(out var available, out failure);
            if (status == TransportSession.OperationResult.Succeeded)
            {
                unavailable = !available;
                if (available)
                {
                    operation = "open state";
                    status = observed.GetOpen(out var open, out failure);
                    if (status == TransportSession.OperationResult.Succeeded)
                    {
                        unavailable = !open;
                        if (open)
                        {
                            changes = observed.TakePinChanges();
                            if (changes != 0)
                            {
                                if (TryReadSignals(observed, (changes & SerialPinChange.Ring) != 0, out var state))
                                    signals = state;
                            }
                        }
                    }
                }
            }
            unavailable |= observed.IsQuarantined;
        }

        RetiringSession? retiring = null;
        lock (lifecycleLock)
        {
            if (!ReferenceEquals(maintenance, cycle) || !cycle.Active || disposed || !ConnectionRequested ||
                !ReferenceEquals(port, observed) || ConnectionState != SerialConnectionState.Connected) return;
            if (status == TransportSession.OperationResult.Failed)
                ReportError(new TraceText(TraceCategory.Transport, $"transport {operation} query failed", failure), observed.EndpointName);
            if (changes != 0) ReportTrace(TraceCategory.Signals, $"pin changed: {changes}", TraceFlags.Detail | TraceFlags.Noisy, observed.EndpointName);
            if (unavailable || observed.IsQuarantined)
            {
                ReportTrace(TraceCategory.Transport, "transport unavailable; preserving connection request and releasing transport.", endpointName: observed.EndpointName);
                retiring = DetachSession();
            }
            else if (signals is { } state) PublishSignalState(state);
        }
        if (retiring is not null) ReleaseRetirement(retiring);
    }

    private void RecordRecoveryFailure(Exception e, string? endpointName = null)
    {
        var signature = $"{e.GetType().FullName}: {e.Message}";
        if (!StringComparer.Ordinal.Equals(signature, recoveryFailureSignature))
        {
            recoveryFailureSignature = signature; repeatedRecoveryFailures = 1;
            ReportError(new RecoveryTrace(TraceRecoveryStage.Failed, RecoveryAttempts, recoverySw.Elapsed, e), endpointName); return;
        }
        repeatedRecoveryFailures++;
        ReportError(new RecoveryTrace(TraceRecoveryStage.Failed, RecoveryAttempts, recoverySw.Elapsed, e), endpointName,
            repeatedRecoveryFailures > 3 ? TraceFlags.Noisy : TraceFlags.None);
    }

    private SerialMessagePipeline CreateReceivePipeline(TransportSession current) =>
        new SerialMessagePipeline(
            current, protocolSettings.CreateMessageDecoder(),
            message => HandleDecodedMessage(current, message),
            () => TimeSpan.FromMilliseconds(Math.Max(1, MaximumMillisecondsSilenceInMessage)),
            e => ReportReceiveError(current, "receive exception", e),
            e => ReportReceiveError(current, "receive consumer exception", e),
            bytes => OnBytesAcquired(current, bytes),
            message => OnMessageDecoded(current, message),
            beforeWorkerStart: beforeWorkerStart,
            rawBytesAcquired: bytes => OnRawBytesAcquired(current, bytes));

    private Thread StartThread(ThreadStart action, string role)
    {
        var thread = new Thread(action) { Name = $"SerialChannel {instanceNumber} {role}", IsBackground = true };
        beforeWorkerStart?.Invoke(thread);
        thread.Start(); return thread;
    }

    // Called only under lifecycleLock, while owning a published session. Detach all channel references
    // before waiting for any old worker or transport. Connect rejects until this retirement completes.
    private RetiringSession DetachSession()
    {
        var retiring = new RetiringSession(port!, txSession, receivePipeline);
        retirement = retiring;
        // Serialize command admission with Stop before publishing detachment.
        retiring.Transmit?.Stop();
        ConnectionState = SerialConnectionState.Disconnecting;
        port = null;
        txSession = null;
        receivePipeline = null;
        retiring.Transport.StopAdmission();
        lastSignalState = null;
        pendingProtocolSettings = null;
        TrackRetired(retiring.Transport);
        Dispatch(Disconnecting, nameof(Disconnecting), retiring.Transport.EndpointName);
        return retiring;
    }

    // Only the caller that detached the session performs orderly release.
    private void ReleaseRetirement(RetiringSession retiring)
    {
        var success = false;
        try { success = ReleaseSessionResources(retiring.Transport, retiring.Transmit, retiring.Receive); }
        finally
        {
            retiring.Transport.FinishRetirement();
            CompleteRetirement(retiring, success);
        }
    }

    // Shared release for published sessions and partially constructed acquisition candidates.
    // No lifecycleLock is held. A worker that never started has no owner to dispose its handles.
    private bool ReleaseSessionResources(TransportSession p, TxSession? transmit, SerialMessagePipeline? receive)
    {
        var success = true;
        void WorkerTimeout(string message)
        {
            success = false;
            if (p.IsQuarantined) ReportError(TraceCategory.Transport, message, p.EndpointName);
            else p.Quarantine(message);
        }

        try
        {
            transmit?.Stop();
            if (transmit is { Thread: null }) transmit.Dispose();
            receive?.RequestStop();
            p.StopAdmission();
            p.DataReceived -= RxDetected;
            p.PinChanged -= PinChanged;
            if (p.Shutdown(TransportShutdownTimeout, message => ReportError(TraceCategory.Transport, message, p.EndpointName))
                != TransportSession.OperationResult.Succeeded)
                success = false;

            if (receive is not null && !receive.WaitForReceiveExit(WorkerJoinTimeout))
                WorkerTimeout($"receive worker did not stop within {WorkerJoinTimeout.TotalMilliseconds:0} ms; abandoning isolated old pipeline.");
            if (transmit is not null && !JoinWorker(transmit.Thread, WorkerJoinTimeout))
                WorkerTimeout($"transmit worker did not stop within {WorkerJoinTimeout.TotalMilliseconds:0} ms; abandoning isolated old session.");
        }
        catch (Exception e)
        {
            success = false;
            p.Quarantine("unexpected session release failure; transport release is unconfirmed.");
            ReportError(TraceCategory.Transport, $"session release exception: {e}", p.EndpointName);
        }
        return success;
    }

    private bool WaitForRetirement(RetiringSession retiring)
    {
        var completion = retiring.Completion.Task;
        if (completion.Wait(RetirementWaitTimeout) || completion.IsCompleted) return completion.Result;
        // The coordinator should already have returned from the guarded shutdown and worker joins.
        // Isolate it rather than letting a second teardown caller wait indefinitely.
        var reason = $"session retirement did not complete within {RetirementWaitTimeout.TotalSeconds:0} s.";
        if (retiring.Transport.IsQuarantined) ReportError(TraceCategory.Transport, reason, retiring.Transport.EndpointName);
        else retiring.Transport.Quarantine(reason);
        CompleteRetirement(retiring, false);
        return false;
    }

    private void CompleteRetirement(RetiringSession retiring, bool success)
    {
        lock (lifecycleLock)
        {
            if (!ReferenceEquals(retirement, retiring)) return;
            retirement = null;
            FinishConnectionState(retiring.Transport.EndpointName);
            retiring.Completion.TrySetResult(success);
            // A retired transport may remain rooted in native code after a failed release.
            // Do not let its observer reference keep this channel alive.
            retiring.Transport.Quarantined -= OnSessionQuarantined;
        }
    }

    // Called only under lifecycleLock. Connection intent can change while an old session is retiring.
    private void FinishConnectionState(string? endpointName = null)
    {
        if (disposed)
        {
            ConnectionState = SerialConnectionState.Disposed;
            retiredSessions.Clear(); // No further acquisition is possible.
            notifications.Writer.TryComplete();
        }
        else if (ConnectionRequested)
        {
            BeginRecoveryPeriod();
            ConnectionState = SerialConnectionState.Unavailable;
        }
        else
        {
            ConnectionState = SerialConnectionState.Disconnected;
            ReportTrace(TraceCategory.Connection, "disconnected.", endpointName: endpointName);
        }
    }

    private static bool JoinWorker(Thread? thread, TimeSpan timeout) =>
        thread is null || !thread.IsAlive || (thread != Thread.CurrentThread && thread.Join(timeout));

    private static bool CanTransmit(TxSession session) =>
        session.Active && !session.Transport.IsQuarantined;

    private void Transmit(TxSession session)
    {
        ReportTrace(TraceCategory.Worker, "starting Transmit thread.", TraceFlags.Detail, session.Transport.EndpointName);
        try
        {
            session.Stopwatch.Restart();
            WaitHandle[] idleWaits = [session.Transport.QuarantineSignal, session.Signal, session.StopSignal];
            WaitHandle[] pacingWaits = [session.Transport.QuarantineSignal, session.StopSignal];
            while (CanTransmit(session))
            {
                if (session.TakeNext() is not { } command)
                {
                    WaitHandle.WaitAny(idleWaits);
                    continue;
                }

                // Exactly one terminal accounting action for every command taken from this queue.
                // Stop may already have decided its outcome; completion then cannot revise it.
                var status = TransmissionStatus.Abandoned;
                Exception? failure = null;
                byte[]? wire = null;
                var prefixLength = 0;
                try
                {
                    var millisecondsBetweenMessages = MillisecondsBetweenMessages;
                    var millisecondsBetweenBytes = MillisecondsBetweenBytes;
                    var settings = session.ProtocolSettings;
                    prefixLength = settings.TransmitPrefixLength;
                    wire = settings.EncodeFrame(command);
                    if (TransmitFrame(session, wire, millisecondsBetweenMessages, millisecondsBetweenBytes, pacingWaits))
                        status = TransmissionStatus.Written;
                }
                catch (Exception e)
                {
                    status = TransmissionStatus.Failed;
                    failure = e;
                }
                finally
                {
                    session.CompleteCommand(status, failure, Telemetry, result =>
                    {
                        if (result.Status == TransmissionStatus.Written && Trace is not null)
                            ReportTrace(new TransmittedFrameTrace(wire!, prefixLength, command.Length),
                                endpointName: session.Transport.EndpointName);
                        else if (result.Status == TransmissionStatus.Failed)
                            ReportError(new TransmitOutcomeTrace(result), session.Transport.EndpointName);
                        else if (result.Status != TransmissionStatus.Written)
                            ReportTrace(new TransmitOutcomeTrace(result), endpointName: session.Transport.EndpointName);
                    });
                }
            }
        }
        catch (Exception e) { if (CanTransmit(session)) ReportError(TraceCategory.Worker, $"fatal Transmit exception: {e}", session.Transport.EndpointName); }
        finally
        {
            session.Dispose();
            ReportTrace(TraceCategory.Worker, "ending Transmit thread.", TraceFlags.Detail, session.Transport.EndpointName);
        }
    }

    private bool TransmitFrame(TxSession session, byte[] wire, int messageInterval, int byteInterval, WaitHandle[] pacingWaits)
    {
        if (byteInterval < 0)
            return WaitForTransmitPacing(session, messageInterval, pacingWaits) &&
                WriteOnce(session, wire, 0, wire.Length);

        for (var offset = 0; offset < wire.Length; offset++)
        {
            // At a frame boundary both independent minimum intervals apply to the same clock.
            var interval = offset == 0 ? Math.Max(messageInterval, byteInterval) : byteInterval;
            if (!WaitForTransmitPacing(session, interval, pacingWaits)) return false;
            if (!WriteOnce(session, wire, offset, 1, bytePaced: true)) return false;
        }
        return true;
    }

    private static bool WaitForTransmitPacing(TxSession session, int interval, WaitHandle[] pacingWaits)
    {
        while (CanTransmit(session) && session.Stopwatch.Elapsed.TotalMilliseconds < interval)
            if (WaitHandle.WaitAny(pacingWaits, 1) != WaitHandle.WaitTimeout) return false;
        return CanTransmit(session);
    }

    private bool WriteOnce(TxSession session, byte[] wire, int offset, int count, bool bytePaced = false)
    {
        if (!session.TryBeginWrite()) return false;
        // Record authorized attempts, not confirmed native invocations. This evidence is retained
        // even if the write subsequently fails or exceeds its quarantine deadline.
        if (Trace is not null)
        {
            var elapsed = session.Stopwatch.Elapsed.TotalMilliseconds;
            ReportTrace(new WriteAttemptTrace(wire.AsSpan(offset, count).ToArray(), offset, wire.Length, bytePaced, elapsed),
                TraceFlags.Detail, session.Transport.EndpointName);
        }
        var status = session.Transport.WriteBytes(wire, offset, count, out var failure);
        // A failed operation may have transmitted bytes. Apply the configured pacing to the
        // next command from the return of this attempt, just as after a successful write.
        session.Stopwatch.Restart();
        if (!CanTransmit(session)) return false; // Quarantine has its own diagnostic.
        if (status != TransportSession.OperationResult.Succeeded)
            throw new IOException($"transport write returned {status} at byte offset {offset} of {wire.Length}.", failure);
        return true;
    }

    private bool IsCurrentReceive(TransportSession current) =>
        !disposed && ReferenceEquals(port, current) && !current.IsQuarantined;

    private void OnRawBytesAcquired(TransportSession current, ReadOnlyMemory<byte> bytes)
    {
        // Record the read before attempting to enter the decoder gate. Retirement may still
        // discard the block, and that must not erase the observed acquisition.
        if (Trace is not null && !bytes.IsEmpty && IsCurrentReceive(current))
            ReportTrace(new AcquiredBytesTrace(bytes.ToArray()), TraceFlags.Detail, current.EndpointName);
    }

    private void OnBytesAcquired(TransportSession current, ReadOnlyMemory<byte> bytes)
    {
        if (bytes.IsEmpty || !IsCurrentReceive(current)) return;
        lock (lifecycleLock)
        {
            if (!IsCurrentReceive(current)) return;
            Telemetry.RecordBytesReceived(bytes.Length);
            rxSw.Restart();
        }
    }

    private static bool SuppressDelivery(DecodedMessage message) =>
        message.Settings.HasCheckCode && !message.CheckValid && message.Settings.SuppressInvalidMessages;

    private void OnMessageDecoded(TransportSession current, DecodedMessage message)
    {
        // These are decoding observations, not consumer-delivery observations. Admit them with
        // telemetry while the session is current, before the independent receive dispatcher can
        // stall or discard its backlog on retirement.
        lock (lifecycleLock)
        {
            if (!IsCurrentReceive(current)) return;
            var settings = message.Settings;
            Telemetry.RecordMessageReceived();
            if (settings.HasCheckCode && !message.CheckValid) Telemetry.RecordCheckFailure();

            var suppress = SuppressDelivery(message);
            var invalid = !message.FramingValid || (settings.HasCheckCode && !message.CheckValid);
            var handlers = invalid ? Error : Trace;
            if (handlers is null) return;
            var timestamp = DateTime.UtcNow;
            var endpoint = current.EndpointName;
            // Retain the decoder's immutable observation; adapt the evidence on the dispatcher,
            // not on the receive worker holding the decoder lock.
            QueueNotification(() => DeliverDiagnostic(handlers,
                new TraceRecord(timestamp, endpoint, TraceFlags.None, invalid,
                    new ReceivedFrameTrace(ReceivedDataAdapter.Create(message), suppress))));
        }
    }

    private void ReportReceiveError(TransportSession current, string message, Exception failure)
    {
        lock (lifecycleLock)
            if (IsCurrentReceive(current)) ReportError(new TraceText(TraceCategory.Receive, message, failure), current.EndpointName);
    }

    private void HandleDecodedMessage(TransportSession current, DecodedMessage message)
    {
        if (!IsCurrentReceive(current) || SuppressDelivery(message)) return;
        var data = ReceivedDataAdapter.Create(message);
        Action<ReceivedData>? handlers;
        lock (lifecycleLock)
        {
            // Adaptation may have run concurrently with retirement. Admit delivery only for
            // the current session, without ever invoking handlers under the lock.
            if (!IsCurrentReceive(current)) return;
            handlers = DataReceived;
        }
        // A delivery admitted before retirement may finish afterward. Pending deliveries are abandoned.
        DispatchData(data, handlers, current.EndpointName);
    }

    private void ApplyStagedProtocolSettings(TransportSession current, SerialProtocolSettings settings)
    {
        lock (lifecycleLock)
        {
            if (!IsCurrentReceive(current) || !ReferenceEquals(pendingProtocolSettings, settings)) return;
            ApplyProtocolSettings(settings);
            pendingProtocolSettings = null;
            ReportTrace(new ProtocolSettingsTrace(settings), TraceFlags.Detail, current.EndpointName);
        }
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
        return ReceivedDataAdapter.Create(decoded ?? throw new InvalidOperationException("Silence decoder produced no message."));
    }

    private void RxDetected(object sender, SerialDataReceivedEventArgs e)
    {
        var current = port;
        if (current is null || !ReferenceEquals(sender, current)) return;
        var pipeline = receivePipeline;
        if (pipeline is null || !ReferenceEquals(port, current) || current.IsQuarantined) return;
        Telemetry.RecordReceiveNotification();
        try { pipeline.SignalDataAvailable(); } catch (ObjectDisposedException) { /* Captured old pipeline retired. */ }
    }
    private void PinChanged(object sender, SerialPinChangedEventArgs e)
    {
        var cycle = maintenance;
        if (!ReferenceEquals(sender, port)) return;
        // The session records the notification; native callback threads must not wait for
        // a lane which could itself be blocked inside a driver callback.
        cycle?.Wake();
    }

    private delegate TransportSession.OperationResult SignalQuery(out bool value, out Exception? failure);

    private bool TryReadSignals(TransportSession p, bool ring, out SerialSignalState state)
    {
        bool Read(string name, SignalQuery query, out bool value)
        {
            var result = query(out value, out var failure);
            if (result == TransportSession.OperationResult.Failed)
                ReportError(new TraceText(TraceCategory.Signals, $"transport {name} query failed", failure), p.EndpointName);
            return result == TransportSession.OperationResult.Succeeded;
        }

        state = default;
        // System.IO.Ports cannot get RtsEnable when RTS/CTS handshaking owns the signal.
        // Do not let that unavailable measurement prevent valid input-signal observations.
        bool? rts = null;
        if (!p.RtsOwnedByHandshake)
        {
            if (!Read("RTS", p.GetRts, out var rtsValue)) return false;
            rts = rtsValue;
        }
        if (!Read("CTS", p.GetCts, out var cts) ||
            !Read("DTR", p.GetDtr, out var dtr) ||
            !Read("DSR", p.GetDsr, out var dsr) ||
            !Read("DCD", p.GetDcd, out var dcd)) return false;
        state = new SerialSignalState(rts, cts, dtr, dsr, dcd, ring);
        return true;
    }

    // Only publish a snapshot after the current session has been checked under lifecycleLock.
    private void PublishSignalState(SerialSignalState state, bool force = false)
    {
        if (!force && lastSignalState == state) return;
        lastSignalState = state;
        var endpoint = port?.EndpointName ?? PortSettings.PortName;
        ReportTrace(new SignalStateTrace(state), TraceFlags.Detail | TraceFlags.Noisy, endpoint);
        var handlers = SignalsChanged; if (handlers is null) return;
        QueueNotification(() =>
        {
            foreach (Action<SerialSignalState> handler in handlers.GetInvocationList())
                try { handler(state); } catch (Exception e) { ReportTrace(new TraceText(TraceCategory.Subscriber, "SignalsChanged subscriber exception", e), TraceFlags.Detail, endpoint); }
        });
    }
    private void DispatchData(ReceivedData data, Action<ReceivedData>? handlers, string endpoint)
    {
        if (handlers is null) return;
        foreach (Action<ReceivedData> handler in handlers.GetInvocationList())
            try { handler(data); } catch (Exception e) { ReportTrace(new TraceText(TraceCategory.Subscriber, "DataReceived subscriber exception", e), TraceFlags.Detail, endpoint); }
    }
    private void Dispatch(EventHandler? handlers, string name, string endpoint)
    {
        if (handlers is null) return;
        QueueNotification(() =>
        {
            foreach (EventHandler handler in handlers.GetInvocationList())
                try { handler(this, EventArgs.Empty); } catch (Exception e) { ReportTrace(new TraceText(TraceCategory.Subscriber, $"{name} subscriber exception", e), TraceFlags.Detail, endpoint); }
        });
    }
    private void ReportTrace(TraceCategory category, string message, TraceFlags flags = TraceFlags.None, string? endpointName = null) =>
        ReportTrace(new TraceText(category, message), flags, endpointName);

    private void ReportTrace(TraceObservation observation, TraceFlags flags = TraceFlags.None, string? endpointName = null) =>
        QueueDiagnostic(Trace, observation, flags, false, endpointName ?? PortSettings.PortName);

    private void ReportError(TraceCategory category, string message, string? endpointName = null) =>
        ReportError(new TraceText(category, message), endpointName);

    private void ReportError(TraceObservation observation, string? endpointName = null, TraceFlags flags = TraceFlags.None) =>
        QueueDiagnostic(Error, observation, flags, true, endpointName ?? PortSettings.PortName);

    private void QueueDiagnostic(Action<TraceRecord>? handlers, TraceObservation observation, TraceFlags flags, bool error, string endpoint)
    {
        if (handlers is null) return;
        var record = new TraceRecord(DateTime.UtcNow, endpoint, flags, error, observation);
        QueueNotification(() => DeliverDiagnostic(handlers, record));
    }

    private static void DeliverDiagnostic(Action<TraceRecord> handlers, TraceRecord record)
    {
        foreach (Action<TraceRecord> handler in handlers.GetInvocationList()) try { handler(record); } catch { }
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
    /// Operations that require a live channel throw <see cref="ObjectDisposedException"/> once disposal is requested.
    /// </remarks>
    public void Dispose() => EndConnection(disposing: true);
}
