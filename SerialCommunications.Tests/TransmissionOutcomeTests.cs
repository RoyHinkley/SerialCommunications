using SerialCommunications.Serial;

namespace SerialCommunications.Tests;

public sealed class TransmissionOutcomeTests
{
    [Fact]
    public async Task Rejected_commands_never_request_a_write()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var channel = new SerialChannel(new SerialPortSettings("TEST"), factory);

        Assert.Equal(new TransmissionResult(TransmissionStatus.Rejected, false),
            await channel.CommandAsync(new byte[] { 0x41 }).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(channel.Connect());
        Assert.Equal(new TransmissionResult(TransmissionStatus.Rejected, false),
            await channel.CommandAsync(Array.Empty<byte>()).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, transport.WriteCalls);
        Assert.False(channel.HaveWork);
        Assert.True(channel.Free);
    }

    [Fact]
    public async Task Identical_submissions_have_independent_outcomes_even_with_a_blocked_diagnostic_subscriber()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        var firstFailure = new IOException("first invocation failed");
        var calls = 0;
        transport.BeforeMediationOperation = name =>
        {
            if (name == "write" && Interlocked.Increment(ref calls) == 1) throw firstFailure;
        };
        using var channel = new SerialChannel(new SerialPortSettings("TEST"), factory);
        var traceEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTrace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.Trace += (message, _) =>
        {
            if (!message.Contains("received Command", StringComparison.Ordinal)) return;
            traceEntered.TrySetResult();
            releaseTrace.Task.GetAwaiter().GetResult();
        };

        try
        {
            Assert.True(channel.Connect());
            var first = channel.CommandAsync(new byte[] { 0x41 });
            await traceEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var second = channel.CommandAsync(new byte[] { 0x41 });
            Assert.NotSame(first, second);

            var failed = await first.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(TransmissionStatus.Failed, failed.Status);
            Assert.True(failed.WriteRequested);
            Assert.Same(firstFailure, failed.Failure?.InnerException);
            Assert.Equal(new TransmissionResult(TransmissionStatus.Written, true),
                await second.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(2, transport.WriteCalls);
            Assert.Equal(new byte[] { 0x41 }, Assert.Single(transport.Writes));
            Assert.Equal(1, channel.Telemetry.MessagesTransmitted);

            // The fire-and-forget API shares the same queue without requiring result tracking.
            Assert.True(channel.Command(new byte[] { 0x42 }));
            await Task.Run(channel.WaitForIdle).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(3, transport.WriteCalls);
            Assert.Equal(2, channel.Telemetry.MessagesTransmitted);
        }
        finally { releaseTrace.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Session_stop_finalizes_active_and_queued_commands_without_late_revision(bool writeAuthorized)
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        var owned = new TransportSession(factory, new SerialPortSettings("TEST"));
        Assert.Equal(TransportSession.OperationResult.Succeeded, owned.Acquire());
        using var session = new SerialChannel.TxSession(owned, SerialProtocolSettings.None());
        var active = new TaskCompletionSource<TransmissionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource<TransmissionResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            Assert.True(session.TryEnqueue(new byte[] { 0x41 }, active));
            Assert.Equal(new byte[] { 0x41 }, session.TakeNext());
            if (writeAuthorized) Assert.True(session.TryBeginWrite());
            Assert.True(session.TryEnqueue(new byte[] { 0x42 }, queued));
            session.Stop();

            Assert.Equal(new TransmissionResult(TransmissionStatus.Abandoned, writeAuthorized),
                await active.Task.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(new TransmissionResult(TransmissionStatus.Abandoned, false),
                await queued.Task.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(session.TryBeginWrite());
            Assert.Null(session.CompleteCommand(TransmissionStatus.Written));
            Assert.False(session.HaveWork);
            Assert.Equal(0, transport.WriteCalls);
            Assert.Equal(new TransmissionResult(TransmissionStatus.Abandoned, writeAuthorized), await active.Task);
        }
        finally
        {
            session.Stop();
            owned.Shutdown(TimeSpan.FromSeconds(2), _ => { });
            owned.FinishRetirement();
        }
    }
}
