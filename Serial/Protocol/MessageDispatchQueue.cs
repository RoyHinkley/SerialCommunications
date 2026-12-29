using System.Collections.Concurrent;

namespace SerialCommunications.Serial.Protocol;

/// <summary>Decouples deterministic message decoding from arbitrary consumer work.</summary>
/// <remarks>
/// Completed messages are queued without a fixed bound so a slow consumer cannot stall serial reception or cause
/// silent message loss. Consumers that may block indefinitely should provide their own admission policy upstream.
/// </remarks>
internal sealed class MessageDispatchQueue : IDisposable
{
    private static readonly TimeSpan DecoderLockTimeout = TimeSpan.FromSeconds(2);
    private readonly object decoderLock = new();
    private IMessageDecoder decoder;
    private IMessageDecoder? pendingDecoder;
    private Action? pendingDecoderApplied;
    private readonly Action<DecodedMessage> consumer;
    private readonly Action<DecodedMessage>? decoded;
    private readonly Action<Exception>? consumerError;
    private readonly ConcurrentQueue<DecodedMessage> queue = new();
    private readonly AutoResetEvent signal;
    private readonly Thread worker;
    private readonly WaitHandle? quarantineSignal;
    private readonly Action<string>? quarantine;
    private volatile bool active = true;
    private int disposed;

    public MessageDispatchQueue(
        IMessageDecoder decoder,
        Action<DecodedMessage> consumer,
        Action<Exception>? consumerError = null,
        Action<DecodedMessage>? decoded = null,
        WaitHandle? quarantineSignal = null,
        Action<string>? quarantine = null,
        Action<Thread>? beforeWorkerStart = null)
    {
        this.decoder = decoder ?? throw new ArgumentNullException(nameof(decoder));
        this.consumer = consumer ?? throw new ArgumentNullException(nameof(consumer));
        this.consumerError = consumerError;
        this.decoded = decoded;
        this.quarantineSignal = quarantineSignal;
        this.quarantine = quarantine;
        signal = new(false);
        try
        {
            worker = new Thread(Dispatch) { Name = "serial message dispatch", IsBackground = true };
            beforeWorkerStart?.Invoke(worker);
            worker.Start();
        }
        catch
        {
            signal.Dispose(); // No worker started to take ownership of the handle.
            throw;
        }
    }

    public void Consume(ReadOnlySpan<byte> bytes)
    {
        ThrowIfDisposed();
        if (!EnterDecoder("consume")) return;
        try { ConsumeLocked(bytes); }
        finally { Monitor.Exit(decoderLock); }
    }

    // Account for acquisition and consume the same block in decoder order. A settings request
    // observing that acquisition cannot overtake the block at the decoder boundary.
    public void ConsumeAcquired(ReadOnlyMemory<byte> bytes, Action<ReadOnlyMemory<byte>>? acquired)
    {
        ThrowIfDisposed();
        if (!EnterDecoder("consume")) return;
        try
        {
            acquired?.Invoke(bytes);
            if (!Stopping) ConsumeLocked(bytes.Span);
        }
        finally { Monitor.Exit(decoderLock); }
    }

    private void ConsumeLocked(ReadOnlySpan<byte> bytes)
    {
        if (pendingDecoder is null)
        {
            decoder.Consume(bytes, Enqueue);
            return;
        }

        var offset = 0;
        while (offset < bytes.Length && pendingDecoder is not null && !Stopping)
            decoder.Consume(bytes.Slice(offset++, 1), Enqueue);

        if (offset < bytes.Length && !Stopping)
            decoder.Consume(bytes[offset..], Enqueue);
    }

    public void SilenceElapsed()
    {
        ThrowIfDisposed();
        if (!EnterDecoder("silence")) return;
        try
        {
            var previous = decoder;
            previous.SilenceElapsed(Enqueue);
            // If silence resolved the old frame and triggered a transition, it also
            // applies to any following bytes transferred to the replacement.
            if (!ReferenceEquals(previous, decoder) && !Stopping)
                decoder.SilenceElapsed(Enqueue);
        }
        finally { Monitor.Exit(decoderLock); }
    }

    /// <summary>
    /// Replaces the decoder immediately when no incomplete message is buffered; otherwise stages it for the next
    /// decoded message boundary. The optional internal admission check runs in decoder order, before the change
    /// is installed. False means that the request was not admitted (e.g. the session retired).
    /// </summary>
    public bool StageDecoder(IMessageDecoder replacement, Action? applied = null, Func<bool>? admit = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(replacement);
        if (!EnterDecoder("stage settings")) return false;
        try
        {
            if (admit is not null && !admit()) return false;
            if (!decoder.HasPendingData)
            {
                decoder = replacement;
                pendingDecoder = null;
                pendingDecoderApplied = null;
                try { applied?.Invoke(); }
                catch (Exception e) { ReportError(e); }
            }
            else
            {
                pendingDecoder = replacement;
                pendingDecoderApplied = applied;
            }
            return true;
        }
        finally { Monitor.Exit(decoderLock); }
    }

    public void Reset()
    {
        ThrowIfDisposed();
        if (!EnterDecoder("reset")) return;
        try
        {
            decoder.Reset();
            ApplyPendingDecoder();
            queue.Clear();
        }
        finally { Monitor.Exit(decoderLock); }
    }

    private bool Stopping => !active || quarantineSignal?.WaitOne(0) == true;

    // Only trusted decoder/notification bookkeeping runs under decoderLock. A caller must not
    // wait for it while holding a channel lifecycle lock. No consumer callback executes here.
    private bool EnterDecoder(string operation)
    {
        if (Stopping) return false;
        if (Monitor.TryEnter(decoderLock, DecoderLockTimeout))
        {
            if (!Stopping) return true;
            Monitor.Exit(decoderLock);
            return false;
        }

        if (Stopping) return false;
        var reason = $"receive decoder lock timed out during {operation} after {DecoderLockTimeout.TotalSeconds:0} s.";
        quarantine?.Invoke(reason);
        throw new TimeoutException(reason);
    }

    private void Enqueue(DecodedMessage message)
    {
        if (!active || quarantineSignal?.WaitOne(0) == true) return;
        try { decoded?.Invoke(message); }
        catch (Exception e) { ReportError(e); }

        if (!active || quarantineSignal?.WaitOne(0) == true) return;
        // A staged change feeds the old decoder one byte at a time. At a corrupt
        // PCE boundary, some of those bytes may already belong to the next frame.
        var lookahead = pendingDecoder is null ? null : decoder.TakePendingBytes();
        ApplyPendingDecoder();
        if (!active || quarantineSignal?.WaitOne(0) == true) return;

        queue.Enqueue(message);
        // Stop may have cleared the backlog just before this enqueue. Do not retain a
        // message that raced the final clear, even if the dispatch worker is already gone.
        if (Stopping) { queue.Clear(); return; }
        try { signal.Set(); } catch (ObjectDisposedException) when (!active) { }

        // Queue the old message before decoding any following bytes with the new
        // settings so delivery and decoded telemetry retain wire order.
        if (lookahead is { Length: > 0 } && !Stopping)
            decoder.Consume(lookahead, Enqueue);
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
            queue.Clear();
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
