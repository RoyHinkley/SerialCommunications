namespace SerialCommunications.Serial.Protocol;

/// <summary>
/// Moves receive acquisition off the transport notification path and reports receive silence independently.
/// </summary>
/// <remarks>
/// <see cref="SignalDataAvailable"/> is deliberately limited to signaling the worker. It never reads, decodes,
/// logs, or invokes application code. The acquisition callback should drain whatever bytes are currently
/// available and feed them to the decoder in blocks. Repeated notifications naturally coalesce while the worker
/// is busy. Silence is a separate observation measured from the most recent notification.
/// </remarks>
internal sealed class ReceivePump : IDisposable
{
    private readonly Action acquireAvailable;
    private readonly Action silenceElapsed;
    private readonly Action<Exception>? acquisitionError;
    private readonly Func<TimeSpan> silenceInterval;
    private readonly AutoResetEvent signal;
    private readonly Thread worker;
    private readonly WaitHandle? quarantineSignal;
    private volatile bool active = true;
    private long notificationVersion;
    private int disposed;

    public ReceivePump(
        Action acquireAvailable,
        Action silenceElapsed,
        TimeSpan silenceInterval,
        Action<Exception>? acquisitionError = null)
        : this(acquireAvailable, silenceElapsed, FixedSilenceInterval(silenceInterval), acquisitionError)
    {
    }

    internal static Func<TimeSpan> FixedSilenceInterval(TimeSpan silenceInterval)
    {
        if (silenceInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(silenceInterval), "Silence interval must be greater than zero.");
        return () => silenceInterval;
    }

    public ReceivePump(
        Action acquireAvailable,
        Action silenceElapsed,
        Func<TimeSpan> silenceInterval,
        Action<Exception>? acquisitionError = null,
        WaitHandle? quarantineSignal = null,
        Action<Thread>? beforeWorkerStart = null)
    {
        this.acquireAvailable = acquireAvailable ?? throw new ArgumentNullException(nameof(acquireAvailable));
        this.silenceElapsed = silenceElapsed ?? throw new ArgumentNullException(nameof(silenceElapsed));
        this.silenceInterval = silenceInterval ?? throw new ArgumentNullException(nameof(silenceInterval));
        this.acquisitionError = acquisitionError;
        this.quarantineSignal = quarantineSignal;
        signal = new(false);
        try
        {
            worker = new Thread(Run) { Name = "serial receive acquisition", IsBackground = true };
            beforeWorkerStart?.Invoke(worker);
            worker.Start();
        }
        catch
        {
            signal.Dispose(); // No worker started to take ownership of the handle.
            throw;
        }
    }

    public void SignalDataAvailable()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        Interlocked.Increment(ref notificationVersion);
        signal.Set();
    }

    private void Run()
    {
        long acquiredVersion = 0;
        long silenceReportedVersion = 0;
        var messageInProgress = false;
        var messageSilenceInterval = TimeSpan.Zero;

        var waits = quarantineSignal is null ? null : new WaitHandle[] { quarantineSignal, signal };
        bool Stopping() => !active || quarantineSignal?.WaitOne(0) == true;
        bool WaitForSignal(TimeSpan timeout) => waits is null
            ? signal.WaitOne(timeout)
            : WaitHandle.WaitAny(waits, timeout) != WaitHandle.WaitTimeout;

        try
        {
            while (!Stopping())
            {
                var version = Volatile.Read(ref notificationVersion);
                if (version == acquiredVersion)
                {
                    WaitForSignal(Timeout.InfiniteTimeSpan);
                    continue;
                }

                if (!messageInProgress)
                {
                    messageSilenceInterval = silenceInterval();
                    if (messageSilenceInterval <= TimeSpan.Zero)
                    {
                        ReportError(new ArgumentOutOfRangeException(nameof(silenceInterval), "Silence interval must be greater than zero."));
                        messageSilenceInterval = TimeSpan.FromMilliseconds(1);
                    }
                    messageInProgress = true;
                }

                acquiredVersion = version;
                try { acquireAvailable(); }
                catch (Exception e) { ReportError(e); }

                while (!Stopping())
                {
                    var observed = Volatile.Read(ref notificationVersion);
                    if (observed != acquiredVersion)
                        break;

                    if (WaitForSignal(messageSilenceInterval))
                        continue;

                    if (Stopping()) break;
                    observed = Volatile.Read(ref notificationVersion);
                    if (observed != acquiredVersion)
                        break;

                    if (silenceReportedVersion != acquiredVersion)
                    {
                        silenceReportedVersion = acquiredVersion;
                        try { silenceElapsed(); }
                        catch (Exception e) { ReportError(e); }
                    }
                    messageInProgress = false;
                    break;
                }
            }
        }
        finally { active = false; signal.Dispose(); }
    }

    private void ReportError(Exception exception)
    {
        if (acquisitionError is null) return;
        try { acquisitionError(exception); }
        catch { }
    }

    // Stop request is independent of worker completion. The worker owns the signal
    // until it exits, including when an underlying call returns after abandonment.
    public void RequestStop()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        active = false;
        try { signal.Set(); } catch (ObjectDisposedException) { }
    }

    public bool WaitForExit(TimeSpan timeout) =>
        worker == Thread.CurrentThread || !worker.IsAlive || worker.Join(timeout);

    public void Dispose()
    {
        RequestStop();
        if (worker != Thread.CurrentThread && worker.IsAlive) worker.Join();
    }
}
