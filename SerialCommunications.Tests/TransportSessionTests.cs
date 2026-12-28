using SerialCommunications.Serial;

namespace SerialCommunications.Tests;

public sealed class TransportSessionTests
{
    private sealed class SingleTransportFactory(FakeSerialTransport transport) : ISerialTransportFactory
    {
        public ISerialTransport Create(SerialPortSettings settings) => transport;
    }

    [Fact]
    public void Acquisition_mediation_and_shutdown_own_one_transport()
    {
        var transport = new FakeSerialTransport();
        var session = new TransportSession(new SingleTransportFactory(transport), new SerialPortSettings("TEST"));
        Assert.Equal(TransportSession.Phase.Acquisition, session.CurrentPhase);
        Assert.Equal(TransportSession.OperationResult.Rejected, session.GetOpen(out var open));

        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        Assert.Equal(TransportSession.Phase.Mediation, session.CurrentPhase);
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.GetOpen(out open));
        Assert.True(open);

        Assert.Equal(
            TransportSession.OperationResult.Succeeded,
            session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
        Assert.Equal(TransportSession.Phase.Closed, session.CurrentPhase);
        Assert.Equal(TransportSession.OperationResult.Rejected, session.GetOpen(out _));
        Assert.Equal(1, transport.CloseCalls);
        Assert.Equal(1, transport.DisposeCalls);
        Assert.Equal(TransportSession.OperationResult.Rejected,
            session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
    }

    [Fact]
    public void Quarantine_is_irreversible_and_suppresses_transport_mediation()
    {
        var transport = new FakeSerialTransport();
        var session = new TransportSession(new SingleTransportFactory(transport), new SerialPortSettings("TEST"));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        var notifications = 0;
        var quarantineEvents = 0;
        session.DataReceived += (_, _) => notifications++;
        session.Quarantined += (_, _) => quarantineEvents++;

        transport.RaiseDataReceived();
        Assert.Equal(1, notifications);

        session.Quarantine("test fault");
        session.Quarantine("duplicate");
        transport.RaiseDataReceived();
        Assert.Equal(TransportSession.OperationResult.Quarantined, session.WriteBytes([0x41], 0, 1));

        Assert.True(session.IsQuarantined);
        Assert.Equal(1, quarantineEvents);
        Assert.Equal(1, notifications);
        Assert.Equal(0, transport.WriteCalls);
        Assert.Equal(TransportSession.OperationResult.Quarantined, session.GetOpen(out _));
        Assert.Equal(TransportSession.OperationResult.Quarantined, session.GetBytesToRead(out var count));
        Assert.Equal(0, count);
        Assert.Equal(TransportSession.OperationResult.Quarantined, session.Acquire());

        Assert.True(session.QuarantineSignal.WaitOne(0));
        // No transport operation, including cleanup, is admitted after quarantine.
        Assert.Equal(TransportSession.OperationResult.Quarantined,
            session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
        Assert.Equal(0, transport.CloseCalls);
        Assert.Equal(0, transport.DisposeCalls);
    }

    [Fact]
    public void Typed_results_distinguish_normal_zero_data_from_rejected_or_failed_operations()
    {
        var transport = new FakeSerialTransport();
        var session = new TransportSession(new SingleTransportFactory(transport), new SerialPortSettings("TEST"));
        Assert.Equal(TransportSession.OperationResult.Rejected, session.ReadBytes(new byte[1], 0, 1, out var count));
        Assert.Equal(0, count);

        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.ReadBytes(new byte[1], 0, 1, out count));
        Assert.Equal(0, count);

        transport.ReadException = new IOException("read failure");
        Assert.Equal(TransportSession.OperationResult.Failed, session.ReadBytes(new byte[1], 0, 1, out count));
        Assert.IsType<IOException>(session.LastFailure);
        Assert.Equal(0, count);

        session.Quarantine("test");
        Assert.Equal(TransportSession.OperationResult.Quarantined, session.ReadBytes(new byte[1], 0, 1, out count));
        Assert.Equal(0, count);
        session.Shutdown(TimeSpan.FromSeconds(2), _ => { });
    }

    [Fact]
    public async Task Shutdown_waits_for_admitted_write_and_rejects_new_operations()
    {
        var transport = new FakeSerialTransport();
        using var gate = new ManualResetEventSlim(false);
        transport.WriteGate = gate;
        var session = new TransportSession(new SingleTransportFactory(transport), new SerialPortSettings("TEST"));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        var write = Task.Run(() => session.WriteBytes([0x41], 0, 1));
        try
        {
            Assert.True(transport.WriteEntered.Wait(TimeSpan.FromSeconds(2)));
            var shutdown = Task.Run(() => session.Shutdown(TimeSpan.FromSeconds(5), _ => { }));
            Assert.True(SpinWait.SpinUntil(() => session.CurrentPhase == TransportSession.Phase.Shutdown, TimeSpan.FromSeconds(2)));
            Assert.Equal(TransportSession.OperationResult.Rejected, session.WriteBytes([0x42], 0, 1));
            Assert.Equal(0, transport.CloseCalls);
            Assert.Equal(0, transport.DisposeCalls);

            gate.Set();
            Assert.Equal(TransportSession.OperationResult.Rejected, await write.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(TransportSession.OperationResult.Succeeded, await shutdown.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(1, transport.CloseCalls);
            Assert.Equal(1, transport.DisposeCalls);
            Assert.False(session.IsQuarantined);
        }
        finally { gate.Set(); await write.WaitAsync(TimeSpan.FromSeconds(2)); }
    }

    [Fact]
    public async Task Shutdown_deadline_quarantines_blocked_read_without_transport_cleanup()
    {
        var transport = new FakeSerialTransport();
        using var gate = new ManualResetEventSlim(false);
        transport.ReadGate = gate;
        var session = new TransportSession(new SingleTransportFactory(transport), new SerialPortSettings("TEST"));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        var read = Task.Run(() => session.ReadBytes(new byte[1], 0, 1, out _));
        try
        {
            Assert.True(transport.ReadEntered.Wait(TimeSpan.FromSeconds(2)));
            Assert.Equal(TransportSession.OperationResult.TimedOut, session.Shutdown(TimeSpan.FromMilliseconds(100), _ => { }));
            Assert.True(session.IsQuarantined);
            Assert.True(session.QuarantineSignal.WaitOne(0));
            Assert.Equal(0, transport.CloseCalls);
            Assert.Equal(0, transport.DisposeCalls);
            gate.Set();
            Assert.Equal(TransportSession.OperationResult.Quarantined, await read.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(TransportSession.OperationResult.Quarantined, session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
            Assert.Equal(0, transport.DisposeCalls);
        }
        finally { gate.Set(); await read.WaitAsync(TimeSpan.FromSeconds(2)); }
    }

    [Fact]
    public void Late_close_completion_after_deadline_does_not_start_dispose()
    {
        var transport = new FakeSerialTransport();
        using var gate = new ManualResetEventSlim(false);
        transport.CloseGate = gate;
        var session = new TransportSession(new SingleTransportFactory(transport), new SerialPortSettings("TEST"));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        try
        {
            Assert.Equal(TransportSession.OperationResult.TimedOut, session.Shutdown(TimeSpan.FromSeconds(1), _ => { }));
            Assert.True(transport.CloseEntered.IsSet);
            Assert.True(session.IsQuarantined);
            Assert.Equal(0, transport.DisposeCalls);
        }
        finally { gate.Set(); }
        Assert.True(transport.CloseExited.Wait(TimeSpan.FromSeconds(2)));
        Assert.False(SpinWait.SpinUntil(() => transport.DisposeCalls != 0, TimeSpan.FromMilliseconds(100)));
        Assert.Equal(TransportSession.OperationResult.Quarantined, session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
    }

    [Fact]
    public void Failed_acquisition_keeps_session_out_of_mediation_and_can_release_transport()
    {
        var transport = new FakeSerialTransport { DiscardInException = new IOException("discard failed") };
        var session = new TransportSession(new SingleTransportFactory(transport), new SerialPortSettings("TEST"));
        Assert.Equal(TransportSession.OperationResult.Failed, session.Acquire());
        Assert.IsType<IOException>(session.LastFailure);
        Assert.Equal(TransportSession.Phase.Acquisition, session.CurrentPhase);
        Assert.Equal(TransportSession.OperationResult.Rejected, session.GetOpen(out _));
        Assert.Equal(TransportSession.OperationResult.Succeeded,
            session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
        Assert.Equal(1, transport.CloseCalls);
        Assert.Equal(1, transport.DisposeCalls);
    }
}
