using SerialCommunications.Serial;

namespace SerialCommunications.Tests;

public sealed class SerialChannelStuckWriteIsolationTests
{
    private static SerialPortSettings Settings() => new("TEST", 115200);
    private static SerialRecoveryPolicy FastRecovery() => new(TimeSpan.FromMilliseconds(20));
    private static TransportSession.MediationTimeouts LongWriteDeadline() =>
        new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));

    [Fact]
    public async Task Disconnect_abandons_uninterruptible_old_transmit_worker_without_contaminating_next_session()
    {
        var factory = new FakeSerialTransportFactory();
        var original = factory.Enqueue();
        var replacement = factory.Enqueue();
        using var oldWriteGate = new ManualResetEventSlim(false);
        original.WriteGate = oldWriteGate;
        original.CloseInterruptsBlockedWrite = false;
        original.DisposeInterruptsBlockedWrite = false;
        using var device = new SerialChannel(Settings(), factory, mediationTimeouts: LongWriteDeadline());

        try
        {
            Assert.True(device.Connect());
            var blocked = device.CommandAsync(new byte[] { 0x11 });
            Assert.True(original.WriteEntered.Wait(TimeSpan.FromSeconds(2)));
            var pending = device.CommandAsync(new byte[] { 0x12 });

            var idleWaiters = Task.WhenAll(Task.Run(device.WaitForIdle), Task.Run(device.WaitForIdle));
            var disconnect = Task.Run(device.Disconnect);
            await idleWaiters.WaitAsync(TimeSpan.FromSeconds(2));
            var blockedResult = await blocked.WaitAsync(TimeSpan.FromSeconds(2));
            var pendingResult = await pending.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(new TransmissionResult(TransmissionStatus.Abandoned, true), blockedResult);
            Assert.Equal(new TransmissionResult(TransmissionStatus.Abandoned, false), pendingResult);
            Assert.False(original.WriteExited.IsSet);
            Assert.False(await disconnect.WaitAsync(TimeSpan.FromSeconds(8)));
            Assert.Equal(SerialConnectionState.Disconnected, device.ConnectionState);
            Assert.False(device.ConnectionRequested);
            Assert.Equal(0, original.CloseCalls);
            Assert.Equal(0, original.DisposeCalls);
            Assert.False(original.WriteExited.IsSet);

            Assert.True(device.Connect());
            Assert.True(device.Command(new byte[] { 0x22 }));
            Assert.True(replacement.WriteExited.Wait(TimeSpan.FromSeconds(2)));
            Assert.Equal(1, replacement.WriteCalls);
            Assert.True(SpinWait.SpinUntil(() => !device.HaveWork, TimeSpan.FromSeconds(2)));

            oldWriteGate.Set();
            Assert.True(original.WriteExited.Wait(TimeSpan.FromSeconds(2)));
            Assert.Equal(blockedResult, await blocked);
            Assert.Equal(pendingResult, await pending);

            Assert.Equal(1, original.WriteCalls);
            Assert.Equal(1, replacement.WriteCalls);
            Assert.Equal(SerialConnectionState.Connected, device.ConnectionState);
            Assert.True(device.Ready);
            Assert.False(device.HaveWork);
        }
        finally { oldWriteGate.Set(); }
    }

    [Fact]
    public async Task Dispose_abandons_uninterruptible_transmit_worker_and_reaches_disposed_state()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var writeGate = new ManualResetEventSlim(false);
        transport.WriteGate = writeGate;
        transport.CloseInterruptsBlockedWrite = false;
        transport.DisposeInterruptsBlockedWrite = false;
        var device = new SerialChannel(Settings(), factory, mediationTimeouts: LongWriteDeadline());

        Assert.True(device.Connect());
        Assert.True(device.Command(new byte[] { 0x31 }));
        Assert.True(transport.WriteEntered.Wait(TimeSpan.FromSeconds(2)));

        var dispose = Task.Run(device.Dispose);
        await dispose.WaitAsync(TimeSpan.FromSeconds(8));

        Assert.Equal(SerialConnectionState.Disposed, device.ConnectionState);
        Assert.False(device.ConnectionRequested);
        Assert.False(device.Ready);
        Assert.Equal(0, transport.CloseCalls);
        Assert.Equal(0, transport.DisposeCalls);
        Assert.False(transport.WriteExited.IsSet);

        writeGate.Set();
        Assert.True(transport.WriteExited.Wait(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, device.Telemetry.MessagesTransmitted);
    }

    [Fact]
    public async Task Blocked_trace_subscriber_does_not_prevent_write_quarantine_or_recovery()
    {
        var factory = new FakeSerialTransportFactory();
        var original = factory.Enqueue();
        var replacement = factory.Enqueue();
        using var writeGate = new ManualResetEventSlim(false);
        original.WriteGate = writeGate;
        using var device = new SerialChannel(Settings(), factory)
        {
            RecoveryPolicy = FastRecovery(),
            MillisecondsBetweenBytes = 0
        };
        var traceEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTrace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        device.Error += record => errors.Enqueue(record.ToString());
        device.Trace += record =>
        {
            if (record.Observation is not WriteAttemptTrace { BytePaced: true }) return;
            traceEntered.TrySetResult();
            releaseTrace.Task.GetAwaiter().GetResult();
        };

        try
        {
            Assert.True(await Task.Run(device.Connect).WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(device.Command(new byte[] { 0x41 }));
            await traceEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(original.WriteEntered.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(SpinWait.SpinUntil(() => factory.Created.Count >= 2 &&
                device.ConnectionState == SerialConnectionState.Connected, TimeSpan.FromSeconds(5)));
            Assert.True(device.Ready);
            Assert.Equal(0, original.CloseCalls);
            Assert.Equal(0, original.DisposeCalls);
            Assert.Equal(0, replacement.WriteCalls);
            Assert.Empty(errors); // Error delivery is behind the blocked trace callback.
        }
        finally
        {
            releaseTrace.TrySetResult();
            writeGate.Set();
        }

        Assert.True(SpinWait.SpinUntil(() => errors.Any(e => e.Contains("transport write timed out")),
            TimeSpan.FromSeconds(2)));
        Assert.True(original.WriteExited.Wait(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Write_deadline_releases_idle_wait_and_recovers_without_availability_loss_or_replay()
    {
        var factory = new FakeSerialTransportFactory();
        var original = factory.Enqueue();
        var replacement = factory.Enqueue();
        using var oldWriteGate = new ManualResetEventSlim(false);
        original.WriteGate = oldWriteGate;
        var deadlines = new TransportSession.MediationTimeouts(
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        using var device = new SerialChannel(Settings(), factory, mediationTimeouts: deadlines) { RecoveryPolicy = FastRecovery() };
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        device.Error += record => errors.Enqueue(record.ToString());

        try
        {
            Assert.True(device.Connect());
            var blocked = device.CommandAsync(new byte[] { 0x41 });
            Assert.True(original.WriteEntered.Wait(TimeSpan.FromSeconds(2)));
            var pending = device.CommandAsync(new byte[] { 0x43 });
            var blockedResult = await blocked.WaitAsync(TimeSpan.FromSeconds(5));
            var pendingResult = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new TransmissionResult(TransmissionStatus.Quarantined, true), blockedResult);
            Assert.Equal(new TransmissionResult(TransmissionStatus.Quarantined, false), pendingResult);
            await Task.Run(device.WaitForIdle).WaitAsync(TimeSpan.FromSeconds(4));

            Assert.True(SpinWait.SpinUntil(
                () => factory.Created.Count >= 2 && device.ConnectionState == SerialConnectionState.Connected,
                TimeSpan.FromSeconds(5)));
            Assert.True(SpinWait.SpinUntil(() => errors.Any(e => e.Contains("transport write timed out")),
                TimeSpan.FromSeconds(2)));
            Assert.True(original.IsAvailable);
            Assert.True(device.ConnectionRequested);
            Assert.True(device.Ready);
            Assert.False(original.WriteExited.IsSet);
            Assert.Equal(0, original.CloseCalls);
            Assert.Equal(0, original.DisposeCalls);
            Assert.Equal(0, replacement.WriteCalls);
            Assert.Equal(0, device.Telemetry.MessagesTransmitted);

            Assert.True(device.Command(new byte[] { 0x42 }));
            Assert.True(replacement.WriteExited.Wait(TimeSpan.FromSeconds(2)));
            Assert.Equal(1, replacement.WriteCalls);
            Assert.Equal(new byte[] { 0x42 }, replacement.Writes.Single());

            oldWriteGate.Set();
            Assert.True(original.WriteExited.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(SpinWait.SpinUntil(() => device.Telemetry.MessagesTransmitted == 1 && !device.HaveWork,
                TimeSpan.FromSeconds(2)));
            Assert.Equal(1, original.WriteCalls);
            Assert.Equal(1, replacement.WriteCalls);
            Assert.Equal(SerialConnectionState.Connected, device.ConnectionState);
            Assert.Equal(blockedResult, await blocked);
            Assert.Equal(pendingResult, await pending);
        }
        finally { oldWriteGate.Set(); }
    }
}
