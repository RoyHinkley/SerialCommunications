using SerialCommunications.Serial;

namespace SerialCommunications.Tests;

public sealed class SerialChannelRecoveryTests
{
    private static SerialPortSettings Settings() => new("TEST", 115200);
    private static SerialRecoveryPolicy FastRecovery(int maximumAttempts = -1) => new(TimeSpan.FromMilliseconds(20), maximumAttempts);

    [Fact]
    public void Failed_initial_connect_is_retried_with_a_fresh_transport()
    {
        var factory = new FakeSerialTransportFactory();
        var failed = factory.Enqueue(); failed.OpenException = new IOException("missing");
        var replacement = factory.Enqueue();
        using var device = new SerialChannel(Settings(), factory) { RecoveryPolicy = FastRecovery() };
        Assert.False(device.Connect());
        Assert.True(SpinWait.SpinUntil(() => device.ConnectionState == SerialConnectionState.Connected, TimeSpan.FromSeconds(2)));
        Assert.True(device.ConnectionRequested); Assert.True(device.Ready); Assert.False(device.RecoveryActive);
        Assert.Equal(1, device.RecoveryAttempts); Assert.Equal(1, device.Telemetry.RecoveryAttempts); Assert.Equal(1, device.Telemetry.SuccessfulRecoveries);
        Assert.Equal(2, factory.Created.Count); Assert.Equal(1, failed.CloseCalls); Assert.Equal(1, failed.DisposeCalls); Assert.True(replacement.IsOpen);
    }

    [Fact]
    public void Disappearing_endpoint_releases_old_transport_and_reacquires_fresh_transport()
    {
        var factory = new FakeSerialTransportFactory(); var original = factory.Enqueue(); var replacement = factory.Enqueue();
        using var device = new SerialChannel(Settings(), factory) { RecoveryPolicy = FastRecovery() };
        var disconnectingEvents = 0; device.Disconnecting += (_, _) => Interlocked.Increment(ref disconnectingEvents); Assert.True(device.Connect());
        original.IsAvailable = false;
        Assert.True(SpinWait.SpinUntil(() => factory.Created.Count >= 2 && device.ConnectionState == SerialConnectionState.Connected, TimeSpan.FromSeconds(2)));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref disconnectingEvents) == 1, TimeSpan.FromSeconds(2)));
        Assert.True(device.ConnectionRequested); Assert.Equal(1, Volatile.Read(ref disconnectingEvents)); Assert.Equal(1, original.CloseCalls); Assert.Equal(1, original.DisposeCalls);
        Assert.Equal(0, original.DataReceivedSubscriptions); Assert.Equal(0, original.PinChangedSubscriptions); Assert.True(replacement.IsOpen);
        Assert.Equal(1, device.Telemetry.SuccessfulRecoveries);
    }

    [Fact]
    public void Explicit_disconnect_cancels_pending_recovery()
    {
        var factory = new FakeSerialTransportFactory(); var failed = factory.Enqueue(); failed.OpenException = new IOException("missing"); factory.Enqueue();
        using var device = new SerialChannel(Settings(), factory) { RecoveryPolicy = new SerialRecoveryPolicy(TimeSpan.FromMilliseconds(250)) };
        Assert.False(device.Connect()); Assert.True(device.Disconnect()); Thread.Sleep(350);
        Assert.False(device.ConnectionRequested); Assert.False(device.RecoveryActive); Assert.Equal(SerialConnectionState.Disconnected, device.ConnectionState); Assert.Single(factory.Created);
    }

    [Fact]
    public void Dispose_cancels_pending_recovery()
    {
        var factory = new FakeSerialTransportFactory(); var failed = factory.Enqueue(); failed.OpenException = new IOException("missing"); factory.Enqueue();
        var device = new SerialChannel(Settings(), factory) { RecoveryPolicy = new SerialRecoveryPolicy(TimeSpan.FromMilliseconds(250)) };
        Assert.False(device.Connect()); device.Dispose(); Thread.Sleep(350);
        Assert.Equal(SerialConnectionState.Disposed, device.ConnectionState); Assert.False(device.ConnectionRequested); Assert.False(device.RecoveryActive); Assert.Single(factory.Created);
    }

    [Fact]
    public async Task Dispose_during_automatic_retirement_prevents_reacquisition()
    {
        var factory = new FakeSerialTransportFactory();
        var original = factory.Enqueue();
        var replacement = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        original.CloseGate = gate;
        using var device = new SerialChannel(Settings(), factory) { RecoveryPolicy = FastRecovery() };
        Assert.True(device.Connect());
        original.IsAvailable = false;

        Task? dispose = null;
        try
        {
            Assert.True(original.CloseEntered.Wait(TimeSpan.FromSeconds(3)));
            Assert.Equal(SerialConnectionState.Disconnecting, device.ConnectionState);
            Assert.True(device.ConnectionRequested);
            dispose = Task.Run(device.Dispose);
            Assert.True(SpinWait.SpinUntil(() => !device.ConnectionRequested, TimeSpan.FromSeconds(2)));
            await Task.Run(() => Assert.Throws<ObjectDisposedException>(() => device.Connect())).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Single(factory.Created);
            Assert.False(dispose.IsCompleted);
        }
        finally { gate.Set(); }

        await dispose!.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(SerialConnectionState.Disposed, device.ConnectionState);
        Assert.False(device.RecoveryActive);
        Assert.Equal(1, original.CloseCalls);
        Assert.Equal(1, original.DisposeCalls);
        Assert.False(replacement.OpenEntered.IsSet);
    }

    [Fact]
    public async Task Disconnect_wins_cleanly_when_recovery_success_is_already_in_flight()
    {
        var factory = new FakeSerialTransportFactory(); var failed = factory.Enqueue(); failed.OpenException = new IOException("missing"); var replacement = factory.Enqueue();
        using var openGate = new ManualResetEventSlim(false); replacement.OpenGate = openGate;
        using var device = new SerialChannel(Settings(), factory) { RecoveryPolicy = FastRecovery() };
        Assert.False(device.Connect()); Assert.True(replacement.OpenEntered.Wait(TimeSpan.FromSeconds(2)));

        var disconnect = Task.Run(device.Disconnect);
        Assert.True(await disconnect.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(await disconnect);
        Assert.False(device.ConnectionRequested);
        Assert.Equal(SerialConnectionState.Disconnected, device.ConnectionState);
        Assert.Equal(0, device.Telemetry.SuccessfulRecoveries);

        openGate.Set();
        Assert.True(SpinWait.SpinUntil(() => replacement.DisposeCalls == 1, TimeSpan.FromSeconds(2)));
        Assert.Equal(1, replacement.CloseCalls);
        Assert.Equal(0, replacement.DataReceivedSubscriptions);
        Assert.Equal(0, replacement.PinChangedSubscriptions);
        Assert.Equal(SerialConnectionState.Disconnected, device.ConnectionState);
    }

    [Fact]
    public void Recovery_stops_at_attempt_limit_without_clearing_connection_intent()
    {
        var factory = new FakeSerialTransportFactory();
        for (var i = 0; i < 3; i++) { var transport = factory.Enqueue(); transport.OpenException = new IOException("missing"); }
        using var device = new SerialChannel(Settings(), factory) { RecoveryPolicy = FastRecovery(maximumAttempts: 2) }; Assert.False(device.Connect());
        Assert.True(SpinWait.SpinUntil(() => device.RecoveryAttempts == 2 && device.ConnectionState == SerialConnectionState.Unavailable && !device.RecoveryActive, TimeSpan.FromSeconds(2)));
        Assert.True(device.ConnectionRequested); Assert.Equal(2, device.Telemetry.RecoveryAttempts); Assert.Equal(3, factory.Created.Count);
        Assert.All(factory.Created, transport => Assert.Equal(1, transport.DisposeCalls));
    }

    [Fact]
    public void Connect_after_recovery_attempt_limit_restarts_recovery_period()
    {
        var factory = new FakeSerialTransportFactory();
        var initial = factory.Enqueue(); initial.OpenException = new IOException("missing");
        var exhausted = factory.Enqueue(); exhausted.OpenException = new IOException("still missing");
        var manualAttempt = factory.Enqueue(); manualAttempt.OpenException = new IOException("still missing");
        var recovered = factory.Enqueue();
        using var device = new SerialChannel(Settings(), factory) { RecoveryPolicy = FastRecovery(maximumAttempts: 1) };

        Assert.False(device.Connect());
        // RecoveryActive is intentionally false while an attempt is in Connecting state, so wait for the
        // stable exhausted state rather than mistaking an in-flight attempt for exhaustion.
        Assert.True(SpinWait.SpinUntil(() => device.RecoveryAttempts == 1 && device.ConnectionState == SerialConnectionState.Unavailable && !device.RecoveryActive, TimeSpan.FromSeconds(2)));
        Assert.True(device.ConnectionRequested);

        Assert.False(device.Connect());
        Assert.True(SpinWait.SpinUntil(() => device.ConnectionState == SerialConnectionState.Connected, TimeSpan.FromSeconds(2)));
        Assert.True(device.ConnectionRequested);
        Assert.True(device.Ready);
        Assert.Equal(1, device.RecoveryAttempts);
        Assert.Equal(4, factory.Created.Count);
        Assert.True(recovered.IsOpen);
    }

    [Fact]
    public void Recovery_after_transport_loss_discards_old_queued_commands()
    {
        var factory = new FakeSerialTransportFactory();
        var original = factory.Enqueue();
        var replacement = factory.Enqueue();
        using var writeGate = new ManualResetEventSlim(false);
        original.WriteGate = writeGate;
        using var device = new SerialChannel(Settings(), factory) { RecoveryPolicy = FastRecovery() };
        Assert.True(device.Connect());

        Assert.True(device.Command(new byte[] { 0x11 }));
        Assert.True(original.WriteEntered.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(device.Command(new byte[] { 0x22 }));
        original.IsAvailable = false;

        // Wait until admission is stopped, then let the write return. Recovery must
        // not close or dispose the transport to interrupt the outstanding call.
        Assert.True(SpinWait.SpinUntil(() => !device.Ready, TimeSpan.FromSeconds(2)));
        Assert.Equal(0, original.CloseCalls);
        Assert.Equal(0, original.DisposeCalls);
        writeGate.Set();

        Assert.True(SpinWait.SpinUntil(() => factory.Created.Count >= 2 && device.ConnectionState == SerialConnectionState.Connected, TimeSpan.FromSeconds(2)));
        Thread.Sleep(100);
        Assert.Equal(1, original.WriteCalls);
        Assert.Equal(0, replacement.WriteCalls);
        Assert.False(device.HaveWork);

        Assert.True(device.Command(new byte[] { 0x33 }));
        Assert.True(replacement.WriteEntered.Wait(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, replacement.WriteCalls);
    }

    [Fact]
    public void Recovery_after_transport_loss_discards_old_partial_receive_state()
    {
        var factory = new FakeSerialTransportFactory();
        var original = factory.Enqueue();
        var replacement = factory.Enqueue();
        using var device = new SerialChannel(Settings(), factory)
        {
            RecoveryPolicy = FastRecovery(),
            MaximumMillisecondsSilenceInMessage = 500
        };
        var delivered = new List<byte[]>();
        var sync = new object();
        device.DataReceived += data => { lock (sync) delivered.Add(data.PayloadBytes.ToArray()); };
        Assert.True(device.Connect());

        original.EnqueueReceived(0x11, 0x12, 0x13);
        original.RaiseDataReceived();
        Assert.True(SpinWait.SpinUntil(() => device.Telemetry.BytesReceived >= 3, TimeSpan.FromSeconds(2)));
        original.IsAvailable = false;

        Assert.True(SpinWait.SpinUntil(() => factory.Created.Count >= 2 && device.ConnectionState == SerialConnectionState.Connected, TimeSpan.FromSeconds(2)));
        replacement.EnqueueReceived(0x21, 0x22);
        replacement.RaiseDataReceived();
        Assert.True(SpinWait.SpinUntil(() => { lock (sync) return delivered.Count >= 1; }, TimeSpan.FromSeconds(2)));

        lock (sync)
        {
            Assert.Single(delivered);
            Assert.Equal(new byte[] { 0x21, 0x22 }, delivered[0]);
        }
    }

    [Fact]
    public async Task Readiness_is_managed_while_availability_query_is_blocked()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        using var device = new SerialChannel(Settings(), factory)
            { RecoveryPolicy = new SerialRecoveryPolicy(TimeSpan.FromMilliseconds(20), MaximumAttempts: 0) };
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        device.Error += record => errors.Enqueue(record.ToString());
        Assert.True(device.Connect());

        transport.BeforeMediationOperation = name =>
        {
            if (name != "availability") return;
            entered.Set();
            gate.Wait();
        };

        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            // Ready, Busy, Idle and Free must not wait for the occupied control lane.
            var status = await Task.Run(() => (device.Ready, device.Busy, device.Idle, device.Free))
                .WaitAsync(TimeSpan.FromMilliseconds(500));
            Assert.Equal((true, false, true, true), status);
            Assert.True(SpinWait.SpinUntil(() => !device.Ready, TimeSpan.FromSeconds(3)));
            Assert.True(SpinWait.SpinUntil(() => device.ConnectionState == SerialConnectionState.Unavailable,
                TimeSpan.FromSeconds(3)));
            Assert.True(SpinWait.SpinUntil(() => errors.Any(e => e.Contains("transport availability timed out")),
                TimeSpan.FromSeconds(2)));
            Assert.True(device.ConnectionRequested);
            Assert.Equal(0, transport.CloseCalls);
            Assert.Equal(0, transport.DisposeCalls);
        }
        finally { gate.Set(); }
    }

    [Fact]
    public void Synchronous_pin_notification_from_control_call_does_not_reenter_driver()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var device = new SerialChannel(Settings(), factory);
        Assert.True(device.Connect());
        using var changed = new ManualResetEventSlim(false);
        device.SignalsChanged += state => { if (state.Cts) changed.Set(); };
        var notified = 0;
        transport.CtsHolding = true;
        transport.BeforeMediationOperation = name =>
        {
            if (name == "availability" && Interlocked.Exchange(ref notified, 1) == 0)
                transport.RaisePinChanged();
        };

        Assert.True(changed.Wait(TimeSpan.FromSeconds(3)));
        Assert.True(device.Ready);
        Assert.Equal(SerialConnectionState.Connected, device.ConnectionState);
        Assert.Equal(0, transport.CloseCalls);
    }


    [Theory]
    [InlineData(SerialHandshake.RequestToSend)]
    [InlineData(SerialHandshake.RequestToSendXOnXOff)]
    public void Handshake_owned_rts_is_unknown_without_preventing_cts_notifications(SerialHandshake handshake)
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        var rtsQueries = 0;
        transport.BeforeMediationOperation = name =>
        {
            if (name != "RTS state") return;
            Interlocked.Increment(ref rtsQueries);
            throw new InvalidOperationException("RTS is owned by hardware handshaking.");
        };
        transport.CtsHolding = false;
        transport.DtrEnable = true;
        transport.DsrHolding = true;
        transport.CDHolding = true;
        using var device = new SerialChannel(new SerialPortSettings("TEST", 115200, Handshake: handshake), factory);
        var signals = new System.Collections.Concurrent.ConcurrentQueue<SerialSignalState>();
        var traces = new System.Collections.Concurrent.ConcurrentQueue<SerialSignalState>();
        device.SignalsChanged += signals.Enqueue;
        device.Trace += record =>
        {
            if (record.Observation is SignalStateTrace signal) traces.Enqueue(signal.State);
        };

        Assert.True(device.Connect());
        Assert.True(SpinWait.SpinUntil(() => signals.Any(s => !s.Cts) && traces.Any(s => !s.Cts), TimeSpan.FromSeconds(2)));
        var initial = signals.First(s => !s.Cts);
        Assert.Null(initial.Rts);
        Assert.True(initial.Dtr);
        Assert.True(initial.Dsr);
        Assert.True(initial.Dcd);
        Assert.Contains("RTS=?", initial.ToString());
        transport.CtsHolding = true;
        transport.RaisePinChanged();
        Assert.True(SpinWait.SpinUntil(() => signals.Any(s => s.Cts) && traces.Any(s => s.Cts), TimeSpan.FromSeconds(2)));
        Assert.All(signals, state => Assert.Null(state.Rts));
        Assert.All(traces, state => Assert.Null(state.Rts));
        Assert.Equal(0, Volatile.Read(ref rtsQueries));
        Assert.True(device.Ready);
    }

    [Fact]
    public async Task Initial_signal_query_timeout_prevents_connected_publication()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        transport.BeforeMediationOperation = name =>
        {
            if (name != "RTS state") return;
            entered.Set();
            gate.Wait();
        };
        using var device = new SerialChannel(Settings(), factory)
            { RecoveryPolicy = new SerialRecoveryPolicy(TimeSpan.FromMilliseconds(20), MaximumAttempts: 0) };
        var connected = 0;
        device.Connected += (_, _) => Interlocked.Increment(ref connected);
        var connect = Task.Run(device.Connect);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));
            Assert.False(await connect.WaitAsync(TimeSpan.FromSeconds(4)));
            Assert.Equal(0, Volatile.Read(ref connected));
            Assert.Equal(SerialConnectionState.Unavailable, device.ConnectionState);
            Assert.False(device.Ready);
            Assert.True(device.ConnectionRequested);
            Assert.Equal(0, transport.CloseCalls);
            Assert.Equal(0, transport.DisposeCalls);
        }
        finally { gate.Set(); }
    }

}
