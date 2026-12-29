using System.Collections.Concurrent;

namespace SerialCommunications.Serial.Protocol;

/// <summary>Decouples deterministic message decoding from arbitrary consumer work.</summary>
/// <remarks>
/// Completed messages are queued without a fixed bound so a slow consumer cannot stall serial reception or cause
/// silent message loss. Consumers that may block indefinitely should provide their own admission policy upstream.
/// </remarks>
internal sealed class MessageDispatchQueue : IDisposable
{
    private readonly object decoderLock = new();
    private IMessageDecoder decoder;
    private IMessageDecoder? pendingDecoder;
    private Action? pendingDecoderApplied;
    private readonly Action<DecodedMessage> consumer;
    private readonly Action<DecodedMessage>? decoded;
    private readonly Action<Exception>? consumerError;
    private readonly ConcurrentQueue<DecodedMessage> queue = new();
    private readonly AutoResetEvent signal = new(false);
    private readonly Thread worker;
    private readonly WaitHandle? quarantineSignal;
    private volatile bool active = true;
    private int disposed;

    public MessageDispatchQueue(
        IMessageDecoder decoder,
        Action<DecodedMessage> consumer,
        Action<Exception>? consumerError = null,
        Action<DecodedMessage>? decoded = null,
        WaitHandle? quarantineSignal = null)
    {
        this.decoder = decoder ?? throw new ArgumentNullException(nameof(decoder));
        this.consumer = consumer ?? throw new ArgumentNullException(nameof(consumer));
        this.consumerError = consumerError;
        this.decoded = decoded;
        this.quarantineSignal = quarantineSignal;
        worker = new Thread(Dispatch) { Name = "serial message dispatch", IsBackground = true };
        worker.Start();
    }

    public void Consume(ReadOnlySpan<byte> bytes)
    {
        ThrowIfDisposed();
        lock (decoderLock)
        {
            if (pendingDecoder is null)
            {
                decoder.Consume(bytes, Enqueue);
                return;
            }

            var offset = 0;
            while (offset < bytes.Length && pendingDecoder is not null)
                decoder.Consume(bytes.Slice(offset++, 1), Enqueue);

            if (offset < bytes.Length)
                decoder.Consume(bytes[offset..], Enqueue);
        }
    }

    public void SilenceElapsed()
    {
        ThrowIfDisposed();
        lock (decoderLock) decoder.SilenceElapsed(Enqueue);
    }

    /// <summary>
    /// Replaces the decoder immediately when no incomplete message is buffered; otherwise stages it for the next
    /// decoded message boundary.
    /// </summary>
    public void StageDecoder(IMessageDecoder replacement, Action? applied = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(replacement);
        lock (decoderLock)
        {
            if (!decoder.HasPendingData)
            {
                decoder = replacement;
                try { applied?.Invoke(); }
                catch (Exception e) { ReportError(e); }
                return;
            }

            pendingDecoder = replacement;
            pendingDecoderApplied = applied;
        }
    }

    public void Reset()
    {
        ThrowIfDisposed();
        lock (decoderLock)
        {
            decoder.Reset();
            ApplyPendingDecoder();
        }
        while (queue.TryDequeue(out _)) { }
    }

    private void Enqueue(DecodedMessage message)
    {
        if (!active || quarantineSignal?.WaitOne(0) == true) return;
        try { decoded?.Invoke(message); }
        catch (Exception e) { ReportError(e); }

        if (!active || quarantineSignal?.WaitOne(0) == true) return;
        ApplyPendingDecoder();
        if (!active || quarantineSignal?.WaitOne(0) == true) return;

        queue.Enqueue(message);
        try { signal.Set(); } catch (ObjectDisposedException) when (!active) { }
    }

    private void ApplyPendingDecoder()
    {
        if (pendingDecoder is null) return;
        decoder = pendingDecoder;
        pendingDecoder = null;
        var applied = pendingDecoderApplied;
        pendingDecoderApplied = null;
        try { applied?.Invoke(); }
        catch (Exception e) { ReportError(e); }
    }

    private void Dispatch()
    {
        var waits = quarantineSignal is null ? null : new WaitHandle[] { quarantineSignal, signal };
        try
        {
            while (active && quarantineSignal?.WaitOne(0) != true)
            {
                if (!queue.TryDequeue(out var message))
                {
                    if (waits is null) signal.WaitOne();
                    else WaitHandle.WaitAny(waits);
                    continue;
                }

                if (!active || quarantineSignal?.WaitOne(0) == true) break;
                try { consumer(message); }
                catch (Exception e) { ReportError(e); }
            }
        }
        finally
        {
            active = false;
            while (queue.TryDequeue(out _)) { }
            signal.Dispose();
        }
    }

    private void ReportError(Exception exception)
    {
        try { consumerError?.Invoke(exception); }
        catch { /* Error reporting must not terminate receive decoding or dispatch. */ }
    }

    public void Dispose()
    {
        // Do not wait for a decoder lock held by a retiring receive worker.
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        active = false;
        queue.Clear(); // Drop the backlog without a per-message drain on the retirement path.
        try { signal.Set(); }
        catch (ObjectDisposedException) { }
        // Deliberately do not join. A consumer is application code and may block indefinitely;
        // serial disconnect/disposal must never inherit that lifetime.
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
}
