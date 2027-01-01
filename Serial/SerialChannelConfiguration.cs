namespace SerialCommunications.Serial;

/// <summary>
/// Reusable configuration for the communications behavior of a <see cref="SerialChannel"/>.
/// </summary>
/// <remarks>
/// This is deliberately independent of persistence, UI representation, named profiles, and application defaults;
/// consumers may construct and store it using their own configuration systems.
/// </remarks>
/// <param name="PortSettings">Serial-port settings used whenever the channel acquires a transport.</param>
public sealed record SerialChannelConfiguration(SerialPortSettings PortSettings)
{
    /// <summary>
    /// Minimum delay in milliseconds between logical messages, independent of byte pacing;
    /// measured from the preceding write return to the first write of the next message.
    /// -1 disables message-level pacing.
    /// </summary>
    public int MillisecondsBetweenMessages { get; init; } = -1;

    /// <summary>
    /// Minimum delay in milliseconds between individual transmitted bytes; -1 writes each logical message
    /// in one transport operation instead of byte pacing.
    /// </summary>
    public int MillisecondsBetweenBytes { get; init; } = -1;

    /// <summary>
    /// Receive silence interval in milliseconds; values below one are treated as one.
    /// </summary>
    /// <remarks>
    /// This interval measures host-side receive acquisition gaps, not physical UART character gaps.
    /// USB serial bridges, driver buffering, notification latency and OS scheduling can produce
    /// acquisition gaps much longer than wire gaps. Choose a value conservatively for the actual
    /// hardware, software and protocol. With silence-delimited framing, it must also be short
    /// enough to distinguish successive messages. Explicit suffix framing can complete a message
    /// without waiting for this timeout. The default is not a universal safe value.
    /// </remarks>
    public int MaximumMillisecondsSilenceInMessage { get; init; } = 5;

    /// <summary>Message framing, check calculation, and invalid-message delivery policy.</summary>
    public SerialProtocolSettings ProtocolSettings { get; init; } = SerialProtocolSettings.From(null, false);

    /// <summary>
    /// Maximum number of outstanding abandoned sessions tolerated before starting a fresh acquisition;
    /// 0 requires all abandoned transport work to return, and 1 (default) allows one such session.
    /// If the new session also hangs the number may temporarily exceed this tolerance by one.
    /// </summary>
    public int MaximumOutstandingAbandonedSessions { get; init; } = 1;

    /// <summary>Policy governing automatic reacquisition after a requested transport becomes unavailable.</summary>
    public SerialRecoveryPolicy RecoveryPolicy { get; init; } = SerialRecoveryPolicy.Default;
}
