namespace SerialCommunications.Serial;

/// <summary>Default human-readable rendering, performed only when requested by a diagnostic consumer.</summary>
internal static class TraceRecordFormatter
{
    public static string Format(TraceRecord record) =>
        $"SerialChannel @{record.EndpointName} {(record.IsError ? "ERROR: " : string.Empty)}{Describe(record.Observation)}";

    private static string Describe(TraceObservation observation) => observation switch
    {
        TraceText text => text.Failure is null ? text.Text : $"{text.Text}: {text.Failure}",
        CommandTrace command => $"received Command \"{BinaryDataFormatter.ToEscapedText(command.PayloadBytes.Span)}\": " +
            (command.Accepted ? "accepted into transmit queue." : $"rejected (not queued): {command.RejectionReason}."),
        WriteAttemptTrace attempt => attempt.BytePaced
            ? $"Transmit byte attempt ({attempt.MillisecondsSinceLastReturn:0} ms since last): {BinaryDataFormatter.ToHexBytes(attempt.Bytes.Span)}"
            : $"Transmit frame attempt ({attempt.MillisecondsSinceLastReturn:0} ms since last): {BinaryDataFormatter.ToHexBytes(attempt.Bytes.Span)}",
        TransmittedFrameTrace frame => $"Transmit: {BinaryDataFormatter.ToHexBytes(frame.WireBytes.Span)}",
        TransmitOutcomeTrace outcome => FormatOutcome(outcome.Result),
        AbandonedCommandsTrace abandoned => $"Transmit session {abandoned.Status}: {abandoned.QueuedCount} queued command(s) abandoned without a write; " +
            (abandoned.HadInProgress ? $"in-progress command abandoned (write requested: {abandoned.WriteRequested})." : "no in-progress command."),
        AcquiredBytesTrace acquisition => $"Acquired: {BinaryDataFormatter.ToHexBytes(acquisition.Bytes.Span)}",
        ReceivedFrameTrace receive => FormatReceived(receive),
        SignalStateTrace signals => $"signals: {signals.State}",
        ProtocolSettingsTrace protocol => FormatProtocol(protocol),
        RecoveryTrace recovery => FormatRecovery(recovery),
        TransportOperationTrace operation => $"transport {operation.Operation}: {operation.Stage} " +
            (operation.Stage == TransportOperationStage.Starting ? $"(deadline {operation.Deadline.TotalMilliseconds:0} ms)" :
                $"({operation.Elapsed.TotalMilliseconds:0.###} ms)"),
        TransportQuarantineTrace quarantine => $"transport session quarantined: {quarantine.Reason}" +
            (quarantine.Deadline is { } deadline ? $" (guard budget {deadline.TotalMilliseconds:0} ms)." : "") +
            " The session cannot be reused. If the endpoint remains unavailable, check the adapter and driver; reconnect the adapter when safe or restart the application/system if necessary.",
        PortSettingsTrace port => FormatPort(port.Settings),
        SerialLineErrorTrace line => $"OS reported serial error: {line.Errors}",
        _ => throw new ArgumentOutOfRangeException(nameof(observation))
    };

    private static string FormatOutcome(TransmissionResult result) => result.Status == TransmissionStatus.Failed
        ? "transmit exception: command abandoned without retry; " +
            (result.WriteRequested ? "delivery is indeterminate." : "no write requested.") + $" {result.Failure}"
        : $"Transmit command {result.Status} (write requested: {result.WriteRequested}).";

    private static string FormatReceived(ReceivedFrameTrace receive)
    {
        var data = receive.Data;
        var wire = BinaryDataFormatter.ToHexBytes(data.WireBytes.Span);
        string text;
        if (!data.FramingValid)
        {
            var check = data.CheckValid is not null ? "; configured check could not be validated" : string.Empty;
            text = $"Receive framing failed: wire bytes {wire}{check}";
        }
        else if (data.CheckValid == false)
        {
            var checkCode = data.ReceivedCheckCode?.ToString($"X{data.CheckBytes.Length * 2}") ?? "n/a";
            text = $"Receive check failed: wire bytes {wire}, " +
                $"check bytes {BinaryDataFormatter.ToHexBytes(data.CheckBytes.Span)}, received {checkCode}, " +
                $"residue {data.CalculatedResidue?.ToString("X4") ?? "n/a"}, " +
                $"expected {data.ExpectedResidue?.ToString("X4") ?? "n/a"}";
        }
        else
            text = $"Receive message: {BinaryDataFormatter.ToEscapedText(data.PayloadBytes.Span)}; wire bytes {wire}";
        return receive.Suppressed ? text + "; delivery suppressed." : text;
    }

    private static string FormatPort(SerialPortSettings settings) =>
        $"acquiring with {settings.BaudRate} baud, {settings.DataBits} data bits, {settings.Parity} parity, " +
        $"{settings.StopBits} stop bits, handshake={settings.Handshake}, DTR={settings.DtrEnable}, " +
        (settings.Handshake is SerialHandshake.RequestToSend or SerialHandshake.RequestToSendXOnXOff
            ? "RTS owned by handshake" : $"RTS={settings.RtsEnable}");

    private static string FormatProtocol(ProtocolSettingsTrace protocol)
    {
        var settings = protocol.Settings;
        var text = $"{protocol.Stage} protocol settings: layout={settings.Layout}, S={BinaryDataFormatter.ToHexBytes(settings.Start)}, " +
            $"E={BinaryDataFormatter.ToHexBytes(settings.End)}, check={settings.CheckKind}, suppress invalid={settings.SuppressInvalidMessages}";
        return settings.CheckKind != MessageCheckKind.Crc16 ? text :
            text + $", polynomial={settings.Polynomial:X4}, initial={settings.InitialValue:X4}, residue={settings.ExpectedResidue:X4}, " +
            $"post invert={settings.PostInvert}, MS bit first={settings.MsBitFirst}, MS byte first={settings.MsByteFirst}";
    }

    private static string FormatRecovery(RecoveryTrace recovery) => recovery.Stage switch
    {
        TraceRecoveryStage.Attempt => $"recovery connection attempt {recovery.Attempts}...",
        TraceRecoveryStage.Recovered => $"connection recovered after {recovery.Attempts} attempt{(recovery.Attempts == 1 ? "" : "s")} and {recovery.Elapsed.TotalSeconds:0.0} s.",
        TraceRecoveryStage.Exhausted => $"automatic recovery stopped after {recovery.Attempts} attempt{(recovery.Attempts == 1 ? "" : "s")} and {recovery.Elapsed.TotalSeconds:0.0} s; connection remains requested and unavailable.",
        TraceRecoveryStage.Failed => $"recovery attempt {recovery.Attempts} failed: {recovery.Failure?.GetType().FullName}: {recovery.Failure?.Message}",
        _ => throw new ArgumentOutOfRangeException(nameof(recovery))
    };
}
