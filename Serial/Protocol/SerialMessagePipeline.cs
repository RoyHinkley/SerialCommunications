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
        TransportSession session,
        IMessageDecoder decoder,
        Action<DecodedMessage> messageReceived,
        TimeSpan silenceInterval,
        Action<Exception>? receiveError = null,
        Action<Exception>? consumerError = null,
        Action<ReadOnlyMemory<byte>>? bytesAcquired = null,
        Action<DecodedMessage>? messageDecoded = null,
        int acquisitionBufferSize = 4096)
        : this(session, decoder, messageReceived, ReceivePump.FixedSilenceInterval(silenceInterval),
            receiveError, consumerError, bytesAcquired, messageDecoded, acquisitionBufferSize)
    {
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
        Action<Thread>? beforeWorkerStart = null,
        Action<ReadOnlyMemory<byte>>? rawBytesAcquired = null)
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
                bytes =>
                {
                    rawBytesAcquired?.Invoke(bytes);
                    dispatch.ConsumeAcquired(bytes, bytesAcquired);
                }, acquisitionBufferSize);
            Func<bool> stopRequested = () => Volatile.Read(ref disposed) != 0;
            receivePump = new ReceivePump(
                () => acquirer.DrainAvailable(stopRequested),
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

    /// <summary>Requests stop without waiting for receive acquisition or consumer callbacks.</summary>
    /// <remarks>The session owner controls transport shutdown and uses <see cref="WaitForReceiveExit"/> when
    /// termination must be confirmed within a bounded interval.</remarks>
    public void Dispose() => RequestStop();
}
