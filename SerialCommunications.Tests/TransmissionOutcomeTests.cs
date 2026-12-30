using System.Collections.Concurrent;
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
    public async Task Trace_and_error_report_complementary_diagnostics()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        transport.BeforeMediationOperation = name =>
        {
            if (name == "write") throw new IOException("diagnostic write failure");
        };
        using var channel = new SerialChannel(new SerialPortSettings("TEST"), factory);
        var traces = new ConcurrentQueue<(string Message, TraceFlags Flags)>();
        channel.Trace += record => traces.Enqueue((record.ToString(), record.Flags));
        var errors = new ConcurrentQueue<string>();
        channel.Error += record => errors.Enqueue(record.ToString());

        Assert.False(channel.Command(new byte[] { 0x41 }));
        Assert.True(channel.Connect());
        Assert.False(channel.Command(Array.Empty<byte>()));
        Assert.True(channel.Command(new byte[] { 0x42 }));
        await Task.Run(channel.WaitForIdle).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(SpinWait.SpinUntil(() => !errors.IsEmpty, TimeSpan.FromSeconds(2)));
        Assert.Contains(traces, entry => entry.Flags == TraceFlags.None &&
            entry.Message.Contains("rejected (not queued): no ready transmit session", StringComparison.Ordinal));
        Assert.Contains(traces, entry => entry.Flags == TraceFlags.None &&
            entry.Message.Contains("rejected (not queued): empty payload", StringComparison.Ordinal));
        Assert.Contains(traces, entry => entry.Flags == TraceFlags.Detail &&
            entry.Message.Contains("received Command \"B\": accepted into transmit queue.", StringComparison.Ordinal));
        Assert.Contains(traces, entry => entry.Flags == TraceFlags.Detail &&
            entry.Message.Contains("Transmit frame attempt (", StringComparison.Ordinal) &&
            entry.Message.EndsWith("ms since last): 42", StringComparison.Ordinal));
        var error = Assert.Single(errors);
        Assert.Contains("ERROR: transmit exception", error);
        Assert.Contains("diagnostic write failure", error);
        Assert.DoesNotContain(traces, entry => entry.Message == error);
        Assert.DoesNotContain(traces, entry => entry.Message.Contains("diagnostic write failure", StringComparison.Ordinal));
        Assert.Equal(1, transport.WriteCalls);
        Assert.Equal(0, channel.Telemetry.MessagesTransmitted);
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
        channel.Trace += record =>
        {
            if (record.Observation is not CommandTrace) return;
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
        var traces = new List<TraceObservation>();
        using var session = new SerialChannel.TxSession(owned, SerialProtocolSettings.None(), (observation, _) => traces.Add(observation));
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
            var abandoned = Assert.IsType<AbandonedCommandsTrace>(Assert.Single(traces));
            Assert.Equal(1, abandoned.QueuedCount);
            Assert.True(abandoned.HadInProgress);
            Assert.Equal(writeAuthorized, abandoned.WriteRequested);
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
