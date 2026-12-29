using SerialCommunications.Serial;

namespace SerialCommunications.Tests;

public sealed class ExternalCallGuardTests
{
    [Fact]
    public void Returned_exception_is_reported_without_quarantine()
    {
        var failure = new IOException("ordinary failure");
        var result = ExternalCallGuard.Execute(() => throw failure, TimeSpan.FromSeconds(2));
        Assert.Equal(ExternalCallGuard.Outcome.Faulted, result.Status);
        Assert.Same(failure, result.Exception);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_late_worker_can_exit_after_caller_stops_waiting(bool quarantineFirst)
    {
        using var quarantine = new ManualResetEvent(false);
        var entered = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = quarantineFirst ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(500);
        var waiting = Task.Run(() => ExternalCallGuard.Execute(() =>
        {
            entered.TrySetResult(Thread.CurrentThread);
            release.Task.GetAwaiter().GetResult();
            throw new IOException("late failure");
        }, timeout, quarantineSignal: quarantine));

        Thread? worker = null;
        try
        {
            worker = await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (quarantineFirst) quarantine.Set();
            var result = await waiting.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(quarantineFirst ? ExternalCallGuard.Outcome.Quarantined : ExternalCallGuard.Outcome.TimedOut,
                result.Status);
            Assert.Null(result.Exception);
            Assert.True(worker.IsAlive);
        }
        finally
        {
            release.TrySetResult();
            if (worker is not null) Assert.True(worker.Join(TimeSpan.FromSeconds(2)));
        }
    }
}
