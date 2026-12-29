using System.Collections.Concurrent;
using SerialCommunications.Serial;

namespace SerialCommunications.Tests;

public sealed class SerialChannelAcquisitionEdgeCaseTests
{
    private static SerialPortSettings Settings(string portName = "TEST", int baudRate = 115200) => new(portName, baudRate);
    private static SerialRecoveryPolicy FastRecovery() => new(TimeSpan.FromMilliseconds(20));

    [Fact]
    public async Task Connect_while_connecting_reports_error_and_rejects_without_starting_another_acquisition()
    {
        var factory = new FakeSerialTransportFactory();
        var blocked = factory.Enqueue();
        factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        blocked.OpenGate = gate;
        using var device = new SerialChannel(Settings(), factory);
        var errors = new ConcurrentQueue<string>();
        device.Error += errors.Enqueue;

        var first = Task.Run(device.Connect);
        Assert.True(blocked.OpenEntered.Wait(TimeSpan.FromSeconds(2)));

        Assert.False(device.Connect());
        Assert.Single(factory.Created);
        Assert.True(SpinWait.SpinUntil(() => errors.Any(e => e.Contains("Connect requested while the channel is already connecting", StringComparison.Ordinal)), TimeSpan.FromSeconds(2)));

        gate.Set();
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Single(factory.Created);
        Assert.Equal(SerialConnectionState.Connected, device.ConnectionState);
    }

    [Fact]
    public void Connect_while_connected_reports_error_and_returns_false()
    {
        var factory = new FakeSerialTransportFactory();
        factory.Enqueue();
        using var device = new SerialChannel(Settings(), factory);
        var errors = new ConcurrentQueue<string>();
        device.Error += errors.Enqueue;

        Assert.True(device.Connect());
        Assert.False(device.Connect());

        Assert.Single(factory.Created);
        Assert.True(SpinWait.SpinUntil(() => errors.Any(e => e.Contains("Connect requested while the channel is already connected", StringComparison.Ordinal)), TimeSpan.FromSeconds(2)));
        Assert.Equal(SerialConnectionState.Connected, device.ConnectionState);
        Assert.True(device.Ready);
    }

    [Fact]
    public async Task Disconnect_releases_original_connect_caller_after_redundant_connect_is_rejected()
    {
        var factory = new FakeSerialTransportFactory();
        var blocked = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        blocked.OpenGate = gate;
        using var device = new SerialChannel(Settings(), factory);

        var first = Task.Run(device.Connect);
        Assert.True(blocked.OpenEntered.Wait(TimeSpan.FromSeconds(2)));
        Assert.False(device.Connect());

        Assert.True(await Task.Run(device.Disconnect).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(SerialConnectionState.Disconnected, device.ConnectionState);

        gate.Set();
        Assert.True(SpinWait.SpinUntil(() => blocked.DisposeCalls == 1, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Dispose_can_abandon_blocked_recovery_open_without_hanging()
    {
        var factory = new FakeSerialTransportFactory();
        var failed = factory.Enqueue();
        failed.OpenException = new IOException("missing");
        var blocked = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        blocked.OpenGate = gate;
        var device = new SerialChannel(Settings(), factory) { RecoveryPolicy = FastRecovery() };

        Assert.False(device.Connect());
        Assert.True(blocked.OpenEntered.Wait(TimeSpan.FromSeconds(2)));

        await Task.Run(device.Dispose).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(SerialConnectionState.Disposed, device.ConnectionState);
        Assert.False(device.ConnectionRequested);
        Assert.Equal(0, device.Telemetry.SuccessfulRecoveries);

        gate.Set();
        Assert.True(SpinWait.SpinUntil(() => blocked.DisposeCalls == 1, TimeSpan.FromSeconds(2)));
        Assert.Equal(0, blocked.DataReceivedSubscriptions);
        Assert.Equal(0, blocked.PinChangedSubscriptions);
        Assert.Equal(SerialConnectionState.Disposed, device.ConnectionState);
    }

    [Fact]
    public async Task Command_while_connecting_is_rejected_and_not_staged_for_session()
    {
        var factory = new FakeSerialTransportFactory();
        var blocked = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        blocked.OpenGate = gate;
        using var device = new SerialChannel(Settings(), factory);

        var connect = Task.Run(device.Connect);
        Assert.True(blocked.OpenEntered.Wait(TimeSpan.FromSeconds(2)));
        Assert.Equal(SerialConnectionState.Connecting, device.ConnectionState);

        Assert.False(device.Command(new byte[] { 0x41 }));
        Assert.False(device.HaveWork);

        gate.Set();
        Assert.True(await connect.WaitAsync(TimeSpan.FromSeconds(2)));
        Thread.Sleep(25);
        Assert.Equal(0, blocked.WriteCalls);
        Assert.False(device.HaveWork);
    }

    [Fact]
    public async Task Protocol_change_while_connecting_applies_to_published_session()
    {
        var options = TestCrc();
        var factory = new FakeSerialTransportFactory();
        var blocked = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        blocked.OpenGate = gate;
        using var device = new SerialChannel(Settings(), factory);

        var connect = Task.Run(device.Connect);
        Assert.True(blocked.OpenEntered.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(device.StageProtocolSettings(SerialProtocolSettings.Crc16(options)));
        Assert.Equal(MessageCheckKind.Crc16, device.ProtocolSettings.CheckKind);
        Assert.Null(device.PendingProtocolSettings);

        gate.Set();
        Assert.True(await connect.WaitAsync(TimeSpan.FromSeconds(2)));
        var payload = new byte[] { 0x10, 0x20, 0x31 };
        Assert.True(device.Command(payload));
        Assert.True(blocked.WriteExited.Wait(TimeSpan.FromSeconds(2)));
        Assert.Equal(new Crc(options).Append(payload), blocked.Writes.Single());
    }

    [Fact]
    public async Task Transport_configuration_change_during_open_does_not_mutate_in_flight_candidate()
    {
        var factory = new FakeSerialTransportFactory();
        var blocked = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        blocked.OpenGate = gate;
        using var device = new SerialChannel(Settings(), factory);

        var connect = Task.Run(device.Connect);
        Assert.True(blocked.OpenEntered.Wait(TimeSpan.FromSeconds(2)));
        device.PortSettings = Settings("NEXT", 57600) with { RtsEnable = false };

        Assert.Equal("TEST", blocked.Settings!.PortName);
        Assert.Equal(115200, blocked.Settings.BaudRate);
        Assert.True(blocked.Settings.RtsEnable);

        gate.Set();
        Assert.True(await connect.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(SerialConnectionState.Connected, device.ConnectionState);
    }

    [Fact]
    public async Task Late_failure_from_abandoned_open_cannot_change_new_session_state_or_report_connect_failure()
    {
        var factory = new FakeSerialTransportFactory();
        var abandoned = factory.Enqueue();
        abandoned.OpenException = new IOException("late failure");
        var replacement = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        abandoned.OpenGate = gate;
        using var device = new SerialChannel(Settings(), factory);
        var errors = new List<string>();
        var sync = new object();
        device.Error += message => { lock (sync) errors.Add(message); };

        var first = Task.Run(device.Connect);
        Assert.True(abandoned.OpenEntered.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(await Task.Run(device.Disconnect).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(device.Connect());
        lock (sync) errors.Clear();

        gate.Set();
        Assert.True(SpinWait.SpinUntil(() => abandoned.DisposeCalls == 1, TimeSpan.FromSeconds(2)));
        Thread.Sleep(25);

        Assert.Equal(SerialConnectionState.Connected, device.ConnectionState);
        Assert.True(device.Ready);
        Assert.True(replacement.IsOpen);
        lock (sync) Assert.DoesNotContain(errors, e => e.Contains("late failure", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cleanup_failure_from_abandoned_open_cannot_change_new_session_state()
    {
        var factory = new FakeSerialTransportFactory();
        var abandoned = factory.Enqueue();
        abandoned.CloseException = new IOException("late close failure");
        abandoned.DisposeException = new IOException("late dispose failure");
        var replacement = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        abandoned.OpenGate = gate;
        using var device = new SerialChannel(Settings(), factory);

        var first = Task.Run(device.Connect);
        Assert.True(abandoned.OpenEntered.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(await Task.Run(device.Disconnect).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(device.Connect());

        gate.Set();
        Assert.True(SpinWait.SpinUntil(() => abandoned.DisposeCalls == 1, TimeSpan.FromSeconds(2)));

        Assert.Equal(SerialConnectionState.Connected, device.ConnectionState);
        Assert.True(device.Ready);
        Assert.True(replacement.IsOpen);
    }

    [Fact]
    public async Task Abandoned_open_never_publishes_connected_event_or_signal_state()
    {
        var factory = new FakeSerialTransportFactory();
        var abandoned = factory.Enqueue();
        abandoned.RtsEnable = true;
        abandoned.CtsHolding = true;
        using var gate = new ManualResetEventSlim(false);
        abandoned.OpenGate = gate;
        using var device = new SerialChannel(Settings(), factory);
        var connected = 0;
        var signals = 0;
        device.Connected += (_, _) => Interlocked.Increment(ref connected);
        device.SignalsChanged += _ => Interlocked.Increment(ref signals);

        var connect = Task.Run(device.Connect);
        Assert.True(abandoned.OpenEntered.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(await Task.Run(device.Disconnect).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(await connect.WaitAsync(TimeSpan.FromSeconds(2)));

        gate.Set();
        Assert.True(SpinWait.SpinUntil(() => abandoned.DisposeCalls == 1, TimeSpan.FromSeconds(2)));
        Assert.Equal(0, Volatile.Read(ref connected));
        Assert.Equal(0, Volatile.Read(ref signals));
    }

    [Fact]
    public async Task Repeated_disconnect_while_open_is_abandoned_remains_idempotent()
    {
        var factory = new FakeSerialTransportFactory();
        var abandoned = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        abandoned.OpenGate = gate;
        using var device = new SerialChannel(Settings(), factory);

        var connect = Task.Run(device.Connect);
        Assert.True(abandoned.OpenEntered.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(await Task.Run(device.Disconnect).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(device.Disconnect());
        Assert.False(await connect.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(SerialConnectionState.Disconnected, device.ConnectionState);

        gate.Set();
        Assert.True(SpinWait.SpinUntil(() => abandoned.DisposeCalls == 1, TimeSpan.FromSeconds(2)));
        Assert.Equal(1, abandoned.CloseCalls);
        Assert.Equal(1, abandoned.DisposeCalls);
    }

    [Fact]
    public async Task Dispose_after_disconnect_with_abandoned_open_prevents_late_publication()
    {
        var factory = new FakeSerialTransportFactory();
        var abandoned = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        abandoned.OpenGate = gate;
        var device = new SerialChannel(Settings(), factory);

        var connect = Task.Run(device.Connect);
        Assert.True(abandoned.OpenEntered.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(await Task.Run(device.Disconnect).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(await connect.WaitAsync(TimeSpan.FromSeconds(2)));
        device.Dispose();

        gate.Set();
        Assert.True(SpinWait.SpinUntil(() => abandoned.DisposeCalls == 1, TimeSpan.FromSeconds(2)));
        Assert.Equal(SerialConnectionState.Disposed, device.ConnectionState);
        Assert.False(device.ConnectionRequested);
        Assert.False(device.Ready);
    }

    [Fact]
    public async Task Manual_connect_during_blocked_recovery_reports_error_and_rejects_without_starting_another_acquisition()
    {
        var factory = new FakeSerialTransportFactory();
        var failed = factory.Enqueue();
        failed.OpenException = new IOException("missing");
        var recovery = factory.Enqueue();
        factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        recovery.OpenGate = gate;
        using var device = new SerialChannel(Settings(), factory) { RecoveryPolicy = FastRecovery() };
        var errors = new ConcurrentQueue<string>();
        device.Error += errors.Enqueue;

        Assert.False(device.Connect());
        Assert.True(recovery.OpenEntered.Wait(TimeSpan.FromSeconds(2)));
        Assert.Equal(SerialConnectionState.Connecting, device.ConnectionState);

        Assert.False(device.Connect());
        Assert.Equal(2, factory.Created.Count);
        Assert.True(SpinWait.SpinUntil(() => errors.Any(e => e.Contains("Connect requested while the channel is already connecting", StringComparison.Ordinal)), TimeSpan.FromSeconds(2)));

        gate.Set();
        Assert.True(SpinWait.SpinUntil(() => device.ConnectionState == SerialConnectionState.Connected, TimeSpan.FromSeconds(2)));
        Assert.Equal(2, factory.Created.Count);
        Assert.Equal(1, device.Telemetry.SuccessfulRecoveries);
    }

    [Fact]
    public async Task Default_capacity_allows_one_replacement_then_suspends_until_actual_return()
    {
        var factory = new FakeSerialTransportFactory();
        var first = factory.Enqueue();
        var second = factory.Enqueue();
        var third = factory.Enqueue();
        using var firstGate = new ManualResetEventSlim(false);
        using var secondGate = new ManualResetEventSlim(false);
        first.OpenGate = firstGate;
        second.OpenGate = secondGate;
        var deadline = TimeSpan.FromSeconds(1);
        using var device = new SerialChannel(Settings(), factory,
            new TransportSession.AcquisitionTimeouts(deadline, deadline, deadline, deadline))
            { RecoveryPolicy = FastRecovery() };
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        device.Error += errors.Enqueue;

        try
        {
            Assert.Equal(1, device.MaximumOutstandingAbandonedSessions);
            Assert.False(await Task.Run(device.Connect).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(first.OpenEntered.IsSet);
            Assert.True(second.OpenEntered.Wait(TimeSpan.FromSeconds(3)));
            Assert.True(SpinWait.SpinUntil(() => errors.Any(e => e.Contains("acquisition suspended")),
                TimeSpan.FromSeconds(5)));
            Assert.Equal(SerialConnectionState.Unavailable, device.ConnectionState);
            Assert.True(device.ConnectionRequested);
            Assert.False(device.RecoveryActive);
            Assert.Equal(1, device.RecoveryAttempts);
            Assert.False(third.OpenEntered.IsSet);
            Assert.Equal(0, first.DisposeCalls);
            Assert.Equal(0, second.DisposeCalls);

            // Disconnect/reconnect does not reset accounting or start an extra attempt.
            Assert.True(await Task.Run(device.Disconnect).WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(await Task.Run(device.Connect).WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(device.ConnectionRequested);
            Assert.False(third.OpenEntered.IsSet);

            firstGate.Set();
            Assert.True(SpinWait.SpinUntil(() => device.ConnectionState == SerialConnectionState.Connected,
                TimeSpan.FromSeconds(5)));
            Assert.True(third.IsOpen);
            Assert.True(device.Ready);
            Assert.Equal(0, first.DiscardOutCalls);
            Assert.Equal(0, first.CloseCalls);
            Assert.Equal(0, first.DisposeCalls);
            Assert.Equal(0, second.CloseCalls);
            Assert.Equal(0, second.DisposeCalls);
        }
        finally { firstGate.Set(); secondGate.Set(); }
    }

    [Fact]
    public async Task Zero_tolerance_waits_for_intentionally_abandoned_acquisition_to_finish()
    {
        var factory = new FakeSerialTransportFactory();
        var abandoned = factory.Enqueue();
        var replacement = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        abandoned.OpenGate = gate;
        using var device = new SerialChannel(Settings(), factory)
            { RecoveryPolicy = FastRecovery(), MaximumOutstandingAbandonedSessions = 0 };
        var connect = Task.Run(device.Connect);
        try
        {
            Assert.True(abandoned.OpenEntered.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(await Task.Run(device.Disconnect).WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(await connect.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(await Task.Run(device.Connect).WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(replacement.OpenEntered.IsSet);
            Assert.True(device.ConnectionRequested);

            gate.Set();
            Assert.True(SpinWait.SpinUntil(() => device.ConnectionState == SerialConnectionState.Connected,
                TimeSpan.FromSeconds(3)));
            Assert.Equal(1, abandoned.DisposeCalls);
            Assert.Equal(0, abandoned.DiscardOutCalls);
            Assert.True(replacement.IsOpen);
        }
        finally { gate.Set(); }
    }

    [Fact]
    public void Configuration_sets_capacity_and_negative_values_are_rejected()
    {
        var factory = new FakeSerialTransportFactory();
        using var device = new SerialChannel(new SerialChannelConfiguration(Settings())
            { MaximumOutstandingAbandonedSessions = 3 }, factory);
        Assert.Equal(3, device.MaximumOutstandingAbandonedSessions);
        Assert.Throws<ArgumentOutOfRangeException>(() => device.MaximumOutstandingAbandonedSessions = -1);
    }

    private static CrcOptions TestCrc() => new()
    {
        Polynomial = 0xA001,
        InitialValue = 0xFFFF,
        ExpectedResidue = 0,
        PostInvert = false,
        MsBitFirst = false,
        MsByteFirst = false
    };
}
