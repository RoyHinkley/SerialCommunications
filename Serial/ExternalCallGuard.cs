namespace SerialCommunications.Serial;

/// <summary>
/// Bounds the caller's wait for a synchronous external operation. A timeout does not
/// cancel the operation; its background thread may remain blocked indefinitely.
/// </summary>
internal static class ExternalCallGuard
{
    internal enum Outcome { Completed, Faulted, TimedOut, Quarantined }

    internal readonly record struct Result(Outcome Status, Exception? Exception = null);

    internal static Result Execute(Action operation, TimeSpan timeout, string? threadName = null, WaitHandle? quarantineSignal = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        if (quarantineSignal?.WaitOne(0) == true) return new Result(Outcome.Quarantined);

        // The waiting caller owns the event, not the potentially abandoned worker. Serialize
        // publication with withdrawal so a late completion never touches a disposed handle.
        using var completed = new ManualResetEvent(false);
        var completionGate = new object();
        var waiting = true;
        Exception? error = null;
        var worker = new Thread(() =>
        {
            System.Diagnostics.Debug.WriteLine($"[HANG] {DateTime.UtcNow:O} guard {threadName} entered; thread={Environment.CurrentManagedThreadId}, background={Thread.CurrentThread.IsBackground}");
            Exception? failure = null;
            try { operation(); }
            catch (Exception ex) { failure = ex; }
            finally
            {
                lock (completionGate)
                {
                    if (waiting)
                    {
                        error = failure;
                        completed.Set();
                    }
                }
                System.Diagnostics.Debug.WriteLine($"[HANG] {DateTime.UtcNow:O} guard {threadName} exiting; thread={Environment.CurrentManagedThreadId}, failure={failure?.GetType().Name}");
            }
        })
        {
            IsBackground = true,
            Name = threadName ?? "serial_external_call"
        };

        try
        {
            if (quarantineSignal?.WaitOne(0) == true) return new Result(Outcome.Quarantined);
            worker.Start();
            if (quarantineSignal is null)
            {
                if (!completed.WaitOne(timeout)) return new Result(Outcome.TimedOut);
            }
            else
            {
                var signaled = WaitHandle.WaitAny([quarantineSignal, completed], timeout);
                if (signaled == 0) return new Result(Outcome.Quarantined);
                if (signaled == WaitHandle.WaitTimeout) return new Result(Outcome.TimedOut);
            }

            lock (completionGate)
                return error is null
                    ? new Result(Outcome.Completed)
                    : new Result(Outcome.Faulted, error);
        }
        finally
        {
            lock (completionGate) waiting = false;
        }
    }
}
