namespace SerialCommunications.Serial;

/// <summary>Terminal disposition of a submitted logical command at the communications layer.</summary>
public enum TransmissionStatus
{
    /// <summary>The command was not admitted (empty payload or unavailable transmit session).</summary>
    Rejected,

    /// <summary>All writes of the command returned successfully and completion was recorded before session termination.</summary>
    Written,

    /// <summary>An ordinary failure prevented completion of the command; no automatic retry occurs.</summary>
    Failed,

    /// <summary>The captured transmit session stopped before recording completion.</summary>
    Abandoned,

    /// <summary>The captured transport session was quarantined before recording completion.</summary>
    Quarantined
}

/// <summary>Outcome of one command submitted through <see cref="SerialChannel.CommandAsync"/>.</summary>
/// <param name="Status">The terminal communications-layer disposition.</param>
/// <param name="WriteRequested">
/// Whether a write was authorized by the transmit session for this command. False means no write was requested;
/// true does not establish that the native call began, how many bytes were delivered, or whether the instrument acted.
/// </param>
/// <param name="Failure">The invocation-specific exception for an ordinary failure, if available; null otherwise.</param>
/// <remarks>Even <see cref="TransmissionStatus.Written"/> is not instrument acknowledgement.
/// An outcome is final; a late native return or subsequent quarantine cannot revise it. Retry and protocol policy belong to the consumer.</remarks>
public readonly record struct TransmissionResult(TransmissionStatus Status, bool WriteRequested, Exception? Failure = null);
