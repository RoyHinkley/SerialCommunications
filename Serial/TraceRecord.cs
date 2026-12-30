namespace SerialCommunications.Serial;

/// <summary>Broad, independent categories of observed communications activity.</summary>
public enum TraceCategory
{
    Connection, Recovery, Transport, Configuration, Command, Transmit, Receive, Signals, Worker, Subscriber
}

/// <summary>One observation queued for the channel's diagnostic dispatcher.</summary>
/// <param name="TimestampUtc">UTC time the library observed the event, not callback delivery or physical-wire time.</param>
/// <param name="EndpointName">The endpoint to which the observation pertains.</param>
/// <param name="Flags">Independent presentation/filter classifications.</param>
/// <param name="IsError">Whether the observation is delivered through <see cref="SerialChannel.Error"/> rather than <see cref="SerialChannel.Trace"/>.</param>
/// <param name="Observation">The classified evidence. Its concrete type identifies the available data.</param>
/// <remarks>
/// The library retains snapshots of byte evidence; consumers should treat them as read-only. Trace and Error
/// are complementary and share an asynchronous dispatcher. ToString supplies a convenient diagnostic line
/// without the timestamp; consumers may render the structured fields differently.
/// </remarks>
public sealed record TraceRecord(DateTime TimestampUtc, string EndpointName, TraceFlags Flags, bool IsError, TraceObservation Observation)
{
    public TraceCategory Category => Observation.Category;
    public override string ToString() => TraceRecordFormatter.Format(this);
}

/// <summary>Evidence specific to a classified diagnostic observation.</summary>
public abstract record TraceObservation(TraceCategory Category);

/// <summary>Classified explanatory text for irregular conditions and lifecycle/worker notices.</summary>
public sealed record TraceText(TraceCategory Category, string Text, Exception? Failure = null) : TraceObservation(Category);

/// <summary>A command submission, not a transmission outcome. Payload contains the submitted P bytes.</summary>
public sealed record CommandTrace(ReadOnlyMemory<byte> PayloadBytes, bool Accepted, string? RejectionReason = null)
    : TraceObservation(TraceCategory.Command);

/// <summary>
/// A write authorized by the transmit session. This does not establish that a native invocation began.
/// </summary>
/// <param name="Bytes">The exact bytes authorized for this write.</param>
/// <param name="Offset">Offset of the requested bytes in the encoded frame.</param>
/// <param name="FrameLength">Total encoded frame length in bytes.</param>
/// <param name="BytePaced">Whether the logical frame is being written one byte at a time.</param>
/// <param name="MillisecondsSinceLastReturn">Elapsed time from the previous returned write attempt or worker start.</param>
public sealed record WriteAttemptTrace(ReadOnlyMemory<byte> Bytes, int Offset, int FrameLength, bool BytePaced,
    double MillisecondsSinceLastReturn) : TraceObservation(TraceCategory.Transmit);

/// <summary>
/// Exact frame from a command whose writes all returned successfully and whose success was recorded
/// before session termination. This is not an independent physical-wire measurement or device acknowledgement.
/// </summary>
/// <remarks>Prefix and suffix are slices of the exact encoded frame, not reconstructed from later settings.</remarks>
public sealed record TransmittedFrameTrace(ReadOnlyMemory<byte> WireBytes, int PrefixLength, int PayloadLength)
    : TraceObservation(TraceCategory.Transmit)
{
    public ReadOnlyMemory<byte> PrefixBytes => WireBytes[..PrefixLength];
    public ReadOnlyMemory<byte> PayloadBytes => WireBytes.Slice(PrefixLength, PayloadLength);
    public ReadOnlyMemory<byte> SuffixBytes => WireBytes[(PrefixLength + PayloadLength)..];
}

/// <summary>A terminal outcome other than a successfully written frame.</summary>
public sealed record TransmitOutcomeTrace(TransmissionResult Result) : TraceObservation(TraceCategory.Transmit);

/// <summary>Aggregate disposition of queued work when a transmit session stops.</summary>
/// <remarks>Queued commands never requested a write. WriteRequested describes only the in-progress command.</remarks>
public sealed record AbandonedCommandsTrace(TransmissionStatus Status, int QueuedCount, bool HadInProgress, bool WriteRequested)
    : TraceObservation(TraceCategory.Transmit);

/// <summary>Exact bytes acquired from the transport, before assigning message boundaries.</summary>
public sealed record AcquiredBytesTrace(ReadOnlyMemory<byte> Bytes) : TraceObservation(TraceCategory.Receive);

/// <summary>One recognized receive candidate, whether valid or not.</summary>
/// <param name="Data">Exact framing and check evidence.</param>
/// <param name="Suppressed">True if the configured policy withholds this candidate from application delivery;
/// false permits delivery but does not establish that a subscriber ran.</param>
/// <remarks>Invalid candidates are reported through Error; valid candidates through Trace, once each.</remarks>
public sealed record ReceivedFrameTrace(ReceivedData Data, bool Suppressed) : TraceObservation(TraceCategory.Receive);

/// <summary>A snapshot of observed modem/control signal state.</summary>
public sealed record SignalStateTrace(SerialSignalState State) : TraceObservation(TraceCategory.Signals);

/// <summary>Protocol settings selected while disconnected, accepted for decoder-ordered adoption, or applied.</summary>
public enum ProtocolSettingsStage { Selected, Accepted, Applied }

/// <summary>The settings and their observed stage; acceptance does not establish adoption.</summary>
public sealed record ProtocolSettingsTrace(SerialProtocolSettings Settings, ProtocolSettingsStage Stage = ProtocolSettingsStage.Applied) : TraceObservation(TraceCategory.Configuration);

/// <summary>Observed milestones in an automatic recovery period.</summary>
public enum TraceRecoveryStage { Attempt, Recovered, Exhausted, Failed }

/// <summary>Recovery attempt count and elapsed time at an observed milestone.</summary>
public sealed record RecoveryTrace(TraceRecoveryStage Stage, int Attempts, TimeSpan Elapsed, Exception? Failure = null)
    : TraceObservation(TraceCategory.Recovery);

/// <summary>Progress of an admitted transport operation or bounded shutdown wait.</summary>
public enum TransportOperationStage { Starting, Returned, Faulted }

/// <summary>Detailed progress at the managed transport boundary; Starting does not prove that a native call began.</summary>
/// <remarks>Faulted retains the returned exception for structured consumers; the owning channel reports its error separately.
/// Routine successful polling is deliberately not traced.
/// Deadline is the guard budget, not the serial driver's own read/write timeout. No completion is promised after quarantine.</remarks>
public sealed record TransportOperationTrace(string Operation, TransportOperationStage Stage, TimeSpan Deadline, TimeSpan Elapsed, Exception? Failure = null)
    : TraceObservation(TraceCategory.Transport);

/// <summary>Irrevocable quarantine of a session. Driver/OS handle release remains unconfirmed.</summary>
/// <remarks>Operation and Deadline identify an observed transport guard timeout when available.
/// They do not identify the cause of the stall or establish that a particular driver is defective.</remarks>
public sealed record TransportQuarantineTrace(string Reason, string? Operation = null, TimeSpan? Deadline = null)
    : TraceObservation(TraceCategory.Transport);

/// <summary>Serial port settings supplied to the transport for an acquisition, not read back from the driver.</summary>
public sealed record PortSettingsTrace(SerialPortSettings Settings) : TraceObservation(TraceCategory.Configuration);

/// <summary>Serial error indications reported by the operating system, with values matching System.IO.Ports.SerialError.</summary>
/// <remarks>OS and driver support varies; notifications may be omitted, combined or delayed.</remarks>
[Flags]
public enum SerialLineError { ReceiveOverflow = 1, Overrun = 2, ReceiveParity = 4, Frame = 8, TransmitFull = 256 }

/// <summary>An OS-reported serial error notification, not proof of a lost physical connection or a particular corrupt frame.</summary>
public sealed record SerialLineErrorTrace(SerialLineError Errors) : TraceObservation(TraceCategory.Transport);
