using System.Collections.Concurrent;
using SerialCommunications.Serial;

namespace SerialCommunications.Tests;

public sealed class SerialChannelTransportLifecycleTests
{
    private static SerialPortSettings Settings() => new("TEST", 115200);

    [Fact]
    public void Successful_connect_and_disconnect_track_state_intent_and_transport_ownership()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var device = new SerialChannel(Settings(), factory);
        var disconnectingEvents = 0;
        device.Disconnecting += (_, _) => Interlocked.Increment(ref disconnectingEvents);

        Assert.False(device.ConnectionRequested);
        Assert.Equal(SerialConnectionState.Disconnected, device.ConnectionState);

        Assert.True(device.Connect());
        Assert.True(device.ConnectionRequested);
        Assert.Equal(SerialConnectionState.Connected, device.ConnectionState);
        Assert.True(device.Ready);
        Assert.Equal("TEST", transport.Settings!.PortName);
        Assert.Equal(1, transport.DataReceivedSubscriptions);
        Assert.Equal(1, transport.PinChangedSubscriptions);

        Assert.True(device.Disconnect());
        Assert.False(device.ConnectionRequested);
        Assert.Equal(SerialConnectionState.Disconnected, device.ConnectionState);
        Assert.False(device.Ready);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref disconnectingEvents) == 1, TimeSpan.FromSeconds(2)));
        Assert.Equal(0, transport.DataReceivedSubscriptions);
        Assert.Equal(0, transport.PinChangedSubscriptions);
        Assert.Equal(1, transport.CloseCalls);
        Assert.Equal(1, transport.DisposeCalls);
    }

    [Fact]
    public async Task Blocked_connected_subscriber_does_not_delay_communications_or_disposal()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var device = new SerialChannel(Settings(), factory);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new ConcurrentQueue<string>();
        device.Connected += (_, _) =>
        {
            delivered.Enqueue("connected");
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };
        device.Disconnecting += (_, _) => delivered.Enqueue("disconnecting");

        try
        {
            var connect = Task.Run(device.Connect);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(await connect.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(device.Command(new byte[] { 0x41 }));
            Assert.True(SpinWait.SpinUntil(() => device.Telemetry.MessagesTransmitted == 1, TimeSpan.FromSeconds(2)));
            Assert.Equal(1, transport.WriteCalls);

            Assert.True(await Task.Run(device.Disconnect).WaitAsync(TimeSpan.FromSeconds(3)));
            await Task.Run(device.Dispose).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(SerialConnectionState.Disposed, device.ConnectionState);
            Assert.Equal(new[] { "connected" }, delivered.ToArray());
            Assert.False(device.NotificationDeliveryCompleted.IsCompleted);
            Assert.Equal(1, transport.CloseCalls);
            Assert.Equal(1, transport.DisposeCalls);
        }
        finally { release.TrySetResult(); }

        await device.NotificationDeliveryCompleted.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(new[] { "connected", "disconnecting" }, delivered.ToArray());
    }

    [Fact]
    public async Task Connect_is_rejected_without_waiting_for_in_progress_transport_release()
    {
        var factory = new FakeSerialTransportFactory();
        var original = factory.Enqueue();
        var replacement = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        original.CloseGate = gate;
        using var device = new SerialChannel(Settings(), factory);
        Assert.True(device.Connect());

        var disconnect = Task.Run(device.Disconnect);
        try
        {
            Assert.True(original.CloseEntered.Wait(TimeSpan.FromSeconds(2)));
            Assert.Equal(SerialConnectionState.Disconnecting, device.ConnectionState);
            Assert.False(device.Ready);
            Assert.False(await Task.Run(device.Connect).WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Single(factory.Created);
            // Editing protocol settings during retirement must not wait for the native Close.
            var settings = SerialProtocolSettings.Crc16(new CrcOptions(0xFFFF, 0xDAAE, 0x82C0, true, false, false));
            Assert.True(await Task.Run(() => device.StageProtocolSettings(settings)).WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(settings, device.ProtocolSettings);
            Assert.Null(device.PendingProtocolSettings);
        }
        finally { gate.Set(); }

        Assert.True(await disconnect.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(device.Connect());
        Assert.Equal(MessageCheckKind.Crc16, device.ProtocolSettings.CheckKind);
        Assert.Equal(SerialConnectionState.Connected, device.ConnectionState);
        Assert.Equal(1, original.CloseCalls);
        Assert.Equal(1, original.DisposeCalls);
        Assert.True(replacement.IsOpen);
    }

    [Fact]
    public async Task Disconnect_during_automatic_retirement_shares_its_failure_result()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        var replacement = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        transport.CloseGate = gate;
        transport.CloseException = new IOException("close failed");
        using var device = new SerialChannel(Settings(), factory)
        {
            RecoveryPolicy = new SerialRecoveryPolicy(TimeSpan.FromMilliseconds(20))
        };
        Assert.True(device.Connect());
        transport.IsAvailable = false;

        Task<bool>? disconnect = null;
        try
        {
            Assert.True(transport.CloseEntered.Wait(TimeSpan.FromSeconds(3)));
            Assert.True(device.ConnectionRequested);
            disconnect = Task.Run(device.Disconnect);
            Assert.True(SpinWait.SpinUntil(() => !device.ConnectionRequested, TimeSpan.FromSeconds(2)));
            Assert.False(disconnect.IsCompleted);
            Assert.Equal(1, transport.CloseCalls);
            Assert.Equal(0, transport.DisposeCalls);
        }
        finally { gate.Set(); }

        Assert.False(await disconnect!.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(SerialConnectionState.Disconnected, device.ConnectionState);
        Assert.Equal(1, transport.CloseCalls);
        Assert.Equal(1, transport.DisposeCalls);
        Assert.False(replacement.OpenEntered.IsSet);
    }

    [Fact]
    public async Task Disconnect_waits_for_blocked_write_before_touching_transport()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var writeGate = new ManualResetEventSlim(false);
        transport.WriteGate = writeGate;
        using var device = new SerialChannel(Settings(), factory);
        Assert.True(device.Connect());
        Assert.True(device.Command(new byte[] { 0x41 }));
        try
        {
            Assert.True(transport.WriteEntered.Wait(TimeSpan.FromSeconds(2)));
            var disconnect = Task.Run(device.Disconnect);
            Assert.True(SpinWait.SpinUntil(() => !device.Ready, TimeSpan.FromSeconds(2)));
            Assert.Equal(0, transport.CloseCalls);
            Assert.Equal(0, transport.DisposeCalls);

            writeGate.Set();
            Assert.True(await disconnect.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(SerialConnectionState.Disconnected, device.ConnectionState);
            Assert.False(device.ConnectionRequested);
            Assert.Equal(1, transport.CloseCalls);
            Assert.Equal(1, transport.DisposeCalls);
            Assert.Equal(0, transport.DataReceivedSubscriptions);
            Assert.Equal(0, transport.PinChangedSubscriptions);
        }
        finally { writeGate.Set(); }
    }

    [Fact]
    public async Task Disconnect_waits_for_blocked_receive_before_touching_transport()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var readGate = new ManualResetEventSlim(false);
        transport.ReadGate = readGate;
        using var device = new SerialChannel(Settings(), factory);
        Assert.True(device.Connect());
        transport.EnqueueReceived(0x41);
        transport.RaiseDataReceived();
        try
        {
            Assert.True(transport.ReadEntered.Wait(TimeSpan.FromSeconds(2)));
            var disconnect = Task.Run(device.Disconnect);
            Assert.True(SpinWait.SpinUntil(() => !device.Ready, TimeSpan.FromSeconds(2)));
            Assert.Equal(0, transport.CloseCalls);
            Assert.Equal(0, transport.DisposeCalls);

            readGate.Set();
            Assert.True(await disconnect.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(SerialConnectionState.Disconnected, device.ConnectionState);
            Assert.Equal(1, transport.CloseCalls);
            Assert.Equal(1, transport.DisposeCalls);
        }
        finally { readGate.Set(); }
    }

    [Fact]
    public void Failed_open_releases_transport_but_preserves_connection_intent()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        transport.OpenException = new IOException("open failed");
        using var device = new SerialChannel(Settings(), factory);
        var disconnectingEvents = 0;
        device.Disconnecting += (_, _) => Interlocked.Increment(ref disconnectingEvents);

        Assert.False(device.Connect());

        Assert.True(device.ConnectionRequested);
        Assert.Equal(SerialConnectionState.Unavailable, device.ConnectionState);
        Assert.False(device.Ready);
        Assert.Equal(0, Volatile.Read(ref disconnectingEvents));
        Assert.Equal(1, transport.OpenCalls);
        Assert.Equal(1, transport.CloseCalls);
        Assert.Equal(1, transport.DisposeCalls);
        Assert.Equal(0, transport.DataReceivedSubscriptions);
        Assert.Equal(0, transport.PinChangedSubscriptions);
    }

    [Fact]
    public void Failure_after_open_releases_partial_transport_without_fictitious_disconnect()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        transport.DiscardInException = new IOException("discard failed");
        using var device = new SerialChannel(Settings(), factory);
        var disconnectingEvents = 0;
        device.Disconnecting += (_, _) => Interlocked.Increment(ref disconnectingEvents);

        Assert.False(device.Connect());

        Assert.True(device.ConnectionRequested);
        Assert.Equal(SerialConnectionState.Unavailable, device.ConnectionState);
        Assert.False(device.Ready);
        Assert.Equal(0, Volatile.Read(ref disconnectingEvents));
        Assert.Equal(1, transport.OpenCalls);
        Assert.Equal(1, transport.CloseCalls);
        Assert.Equal(1, transport.DisposeCalls);
        Assert.Equal(0, transport.DataReceivedSubscriptions);
        Assert.Equal(0, transport.PinChangedSubscriptions);
    }

    [Fact]
    public void Cleanup_continues_when_close_and_dispose_throw()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        transport.DiscardInException = new IOException("initialization failed");
        transport.CloseException = new IOException("close failed");
        transport.DisposeException = new IOException("dispose failed");
        using var device = new SerialChannel(Settings(), factory);

        Assert.False(device.Connect());

        Assert.Equal(SerialConnectionState.Unavailable, device.ConnectionState);
        Assert.Equal(1, transport.CloseCalls);
        Assert.Equal(1, transport.DisposeCalls);
        Assert.Equal(0, transport.DataReceivedSubscriptions);
        Assert.Equal(0, transport.PinChangedSubscriptions);
        Assert.False(device.Ready);
    }

    [Fact]
    public void Repeated_disconnect_is_harmless_and_does_not_repeat_transport_cleanup()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var device = new SerialChannel(Settings(), factory);
        var disconnectingEvents = 0;
        device.Disconnecting += (_, _) => Interlocked.Increment(ref disconnectingEvents);
        Assert.True(device.Connect());

        Assert.True(device.Disconnect());
        Assert.True(device.Disconnect());

        Assert.Equal(SerialConnectionState.Disconnected, device.ConnectionState);
        Assert.False(device.ConnectionRequested);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref disconnectingEvents) == 1, TimeSpan.FromSeconds(2)));
        Assert.Equal(1, transport.CloseCalls);
        Assert.Equal(1, transport.DisposeCalls);
    }

    [Fact]
    public void Disconnect_from_unavailable_clears_intent_without_recleaning_failed_transport()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        transport.OpenException = new IOException("open failed");
        using var device = new SerialChannel(Settings(), factory);
        Assert.False(device.Connect());

        Assert.True(device.Disconnect());

        Assert.False(device.ConnectionRequested);
        Assert.Equal(SerialConnectionState.Disconnected, device.ConnectionState);
        Assert.Equal(1, transport.CloseCalls);
        Assert.Equal(1, transport.DisposeCalls);
    }

    [Fact]
    public void Manual_connect_after_failed_acquisition_uses_a_fresh_transport()
    {
        var factory = new FakeSerialTransportFactory();
        var failed = factory.Enqueue();
        failed.OpenException = new IOException("missing");
        var replacement = factory.Enqueue();
        using var device = new SerialChannel(Settings(), factory);

        Assert.False(device.Connect());
        Assert.True(device.Connect());

        Assert.Equal(2, factory.Created.Count);
        Assert.Equal(1, failed.DisposeCalls);
        Assert.Equal(SerialConnectionState.Connected, device.ConnectionState);
        Assert.True(device.ConnectionRequested);
        Assert.True(replacement.IsOpen);
    }

    [Fact]
    public void Dispose_is_idempotent_and_disconnect_after_disposal_is_harmless()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        var device = new SerialChannel(Settings(), factory);
        Assert.True(device.Connect());

        device.Dispose();
        device.Dispose();
        Assert.True(device.Disconnect());
        device.Close();

        Assert.Equal(SerialConnectionState.Disposed, device.ConnectionState);
        Assert.False(device.ConnectionRequested);
        Assert.False(device.Ready);
        Assert.Equal(1, transport.CloseCalls);
        Assert.Equal(1, transport.DisposeCalls);
    }

    [Fact]
    public void Ordinary_operations_after_disposal_fail_predictably()
    {
        var factory = new FakeSerialTransportFactory();
        var device = new SerialChannel(Settings(), factory);
        device.Dispose();

        Assert.Throws<ObjectDisposedException>(() => device.Connect());
        Assert.Throws<ObjectDisposedException>(() => device.Command(new byte[] { 0x41 }));
        Assert.Throws<ObjectDisposedException>(() => device.StageProtocolSettings(device.ProtocolSettings));
        Assert.Throws<ObjectDisposedException>(() => device.WaitForIdle());
        Assert.True(device.Disconnect());
    }
}