namespace SerialCommunications.Serial.Protocol;

/// <summary>Composes serial byte acquisition, message decoding, and isolated consumer dispatch.</summary>
/// <remarks>
/// Transport notifications call <see cref="SignalDataAvailable"/> only. Acquisition and decoding run on the
/// receive-pump worker, while completed messages are delivered on the dispatch worker so application work cannot
/// delay continued serial reception.
/// </remarks>
internal sealed class SerialMessagePipeline : IDisposable
{
    private readonly MessageDispatchQueue dispatch;
    private readonly SerialReceiveAcquirer acquirer;
    private readonly ReceivePump receivePump;
    private int disposed;

    public SerialMessagePipeline(
        ISerialTransport transport,
        IMessageDecoder decoder,
        Action<DecodedMessage> messageReceived,
        TimeSpan silenceInterval,
        Action<Exception>? receiveError = null,
        Action<Exception>? consumerError = null,
        Action<ReadOnlyMemory<byte>>? bytesAcquired = null,
        Action<DecodedMessage>? messageDecoded = null,
        int acquisitionBufferSize = 4096)
        : this(transport, decoder, messageReceived, ReceivePump.FixedSilenceInterval(silenceInterval), receiveError, consumerError, bytesAcquired, messageDecoded, acquisitionBufferSize)
    {
    }

    public SerialMessagePipeline(
        ISerialTransport transport,
        IMessageDecoder decoder,
        Action<DecodedMessage> messageReceived,
        Func<TimeSpan> silenceInterval,
        Action<Exception>? receiveError = null,
        Action<Exception>? consumerError = null,
        Action<ReadOnlyMemory<byte>>? bytesAcquired = null,
        Action<DecodedMessage>? messageDecoded = null,
        int acquisitionBufferSize = 4096)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentNullException.ThrowIfNull(messageReceived);
        ArgumentNullException.ThrowIfNull(silenceInterval);

        dispatch = new MessageDispatchQueue(decoder, messageReceived, consumerError, messageDecoded);
        try
        {
            acquirer = new SerialReceiveAcquirer(
                transport,
                bytes => dispatch.ConsumeAcquired(bytes, bytesAcquired),
                acquisitionBufferSize);
            receivePump = new ReceivePump(
                () => acquirer.DrainAvailable(),
                dispatch.SilenceElapsed,
                silenceInterval,
                receiveError);
        }
        catch
        {
            dispatch.Dispose();
            throw;
        }
    }

    /// <summary>Production receive pipeline using the session status-returning I/O API.</summary>
    public SerialMessagePipeline(
        TransportSession session,
        IMessageDecoder decoder,
        Action<DecodedMessage> messageReceived,
        Func<TimeSpan> silenceInterval,
        Action<Exception>? receiveError = null,
        Action<Exception>? consumerError = null,
        Action<ReadOnlyMemory<byte>>? bytesAcquired = null,
        Action<DecodedMessage>? messageDecoded = null,
        int acquisitionBufferSize = 4096,
        Action<Thread>? beforeWorkerStart = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentNullException.ThrowIfNull(messageReceived);
        ArgumentNullException.ThrowIfNull(silenceInterval);
        dispatch = new MessageDispatchQueue(decoder, messageReceived, consumerError, messageDecoded,
            session.QuarantineSignal, session.Quarantine, beforeWorkerStart);
        try
        {
            acquirer = new SerialReceiveAcquirer(session,
                bytes => dispatch.ConsumeAcquired(bytes, bytesAcquired), acquisitionBufferSize);
            receivePump = new ReceivePump(
                () => acquirer.DrainAvailable(),
                dispatch.SilenceElapsed,
                silenceInterval,
                receiveError,
                session.QuarantineSignal,
                beforeWorkerStart);
        }
        catch
        {
            dispatch.Dispose();
            throw;
        }
    }

    /// <summary>Signals transport receive activity without performing receive work on the notification path.</summary>
    public void SignalDataAvailable()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        receivePump.SignalDataAvailable();
    }

    /// <summary>Stages a decoder for adoption immediately after the next completed message.</summary>
    public bool StageDecoder(IMessageDecoder decoder, Action? applied = null, Func<bool>? admit = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        return dispatch.StageDecoder(decoder, applied, admit);
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        dispatch.Reset();
    }

    public void RequestStop()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        receivePump.RequestStop();
        dispatch.Dispose();
    }

    public bool WaitForReceiveExit(TimeSpan timeout) => receivePump.WaitForExit(timeout);

    public void Dispose()
    {
        RequestStop();
        receivePump.Dispose();
    }
}
