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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Retirement_keeps_shared_quarantine_signal_valid_for_late_waiters(bool quarantine)
    {
        var transport = new FakeSerialTransport();
        var session = new TransportSession(new SingleTransportFactory(transport), new SerialPortSettings("TEST"));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.GetBytesToRead(out _));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.GetOpen(out _));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.WriteBytes([0x41], 0, 1));
        var captured = session.QuarantineSignal;

        if (quarantine) session.Quarantine("test retirement");
        var status = session.Shutdown(TimeSpan.FromSeconds(2), _ => { });
        Assert.Equal(quarantine ? TransportSession.OperationResult.Quarantined :
            TransportSession.OperationResult.Succeeded, status);
        session.FinishRetirement();

        Assert.True(session.RetirementComplete);
        Assert.Equal(quarantine, captured.WaitOne(0));
        session.StopAdmission(); // An overlapping or delayed stop request is safe.
        Assert.Equal(quarantine ? TransportSession.OperationResult.Quarantined :
            TransportSession.OperationResult.Rejected, session.GetOpen(out _));
        Assert.Equal(quarantine, captured.WaitOne(0));
        Assert.Equal(quarantine ? 0 : 1, transport.DisposeCalls);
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
        var session = CreateMediationSession(transport, TimeSpan.FromSeconds(5));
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
        var session = CreateMediationSession(transport, TimeSpan.FromSeconds(5));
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
        var observations = new System.Collections.Concurrent.ConcurrentQueue<TraceObservation>();
        var session = new TransportSession(new SingleTransportFactory(transport), new SerialPortSettings("TEST"),
            reportDiagnostic: (observation, _, _) => observations.Enqueue(observation));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        try
        {
            Assert.Equal(TransportSession.OperationResult.TimedOut, session.Shutdown(TimeSpan.FromSeconds(1), _ => { }));
            Assert.True(transport.CloseEntered.IsSet);
            Assert.True(session.IsQuarantined);
            var quarantine = Assert.IsType<TransportQuarantineTrace>(session.QuarantineObservation);
            Assert.Equal("close", quarantine.Operation);
            Assert.True(quarantine.Deadline > TimeSpan.Zero);
            Assert.Contains(observations, x => x is TransportOperationTrace { Operation: "close", Stage: TransportOperationStage.Starting });
            Assert.Equal(0, transport.DisposeCalls);
            session.FinishRetirement();
            Assert.False(session.RetirementComplete);
        }
        finally { gate.Set(); }
        Assert.True(transport.CloseExited.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(SpinWait.SpinUntil(() => session.RetirementComplete, TimeSpan.FromSeconds(2)));
        Assert.False(SpinWait.SpinUntil(() => transport.DisposeCalls != 0, TimeSpan.FromMilliseconds(100)));
        Assert.Equal(TransportSession.OperationResult.Quarantined, session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
        Assert.DoesNotContain(observations, x => x is TransportOperationTrace { Operation: "close", Stage: TransportOperationStage.Returned or TransportOperationStage.Faulted });
        Assert.DoesNotContain(observations, x => x is TransportOperationTrace { Operation: "dispose" });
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

    private sealed class StageFactory(FakeSerialTransport transport, Action<string> beforeStage) : ISerialTransportFactory
    {
        public ISerialTransport Create(SerialPortSettings settings)
        {
            beforeStage("create");
            return transport;
        }
    }

    [Theory]
    [InlineData("create")]
    [InlineData("subscribe_data")]
    [InlineData("subscribe_pin")]
    [InlineData("subscribe_error")]
    [InlineData("open")]
    [InlineData("discard_out")]
    [InlineData("discard_in")]
    public async Task Acquisition_deadline_quarantines_before_any_later_stage(string blockedStage)
    {
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var calls = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void BeforeStage(string name)
        {
            calls.Enqueue(name);
            if (name != blockedStage) return;
            entered.Set();
            gate.Wait();
        }

        var transport = new FakeSerialTransport { BeforeAcquisitionStage = BeforeStage };
        var deadline = TimeSpan.FromSeconds(1);
        var session = new TransportSession(new StageFactory(transport, BeforeStage), new SerialPortSettings("TEST"),
            new TransportSession.AcquisitionTimeouts(deadline, deadline, deadline, deadline));
        string[] stages = ["create", "subscribe_data", "subscribe_pin", "subscribe_error", "open", "discard_out", "discard_in"];
        var expected = stages.Take(Array.IndexOf(stages, blockedStage) + 1).ToArray();
        var acquire = Task.Run(session.Acquire);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));
            Assert.Equal(TransportSession.OperationResult.TimedOut, await acquire.WaitAsync(TimeSpan.FromSeconds(4)));
            Assert.True(session.IsQuarantined);
            Assert.True(session.QuarantineSignal.WaitOne(0));
            Assert.Equal(expected, calls.ToArray());
            Assert.Equal(TransportSession.OperationResult.Quarantined,
                session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
            session.FinishRetirement();
            Assert.False(session.RetirementComplete);
        }
        finally { gate.Set(); }
        Assert.True(SpinWait.SpinUntil(() => session.RetirementComplete, TimeSpan.FromSeconds(3)));
        Assert.Equal(expected, calls.ToArray());
        Assert.Equal(0, transport.CloseCalls);
        Assert.Equal(0, transport.DisposeCalls);
    }

    [Fact]
    public async Task Intentional_abandonment_stops_acquisition_but_allows_orderly_release()
    {
        using var gate = new ManualResetEventSlim(false);
        var transport = new FakeSerialTransport { OpenGate = gate };
        var session = new TransportSession(new SingleTransportFactory(transport), new SerialPortSettings("TEST"));
        var acquire = Task.Run(session.Acquire);
        try
        {
            Assert.True(transport.OpenEntered.Wait(TimeSpan.FromSeconds(2)));
            session.AbandonAcquisition();
        }
        finally { gate.Set(); }
        Assert.Equal(TransportSession.OperationResult.Rejected, await acquire.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(session.IsQuarantined);
        Assert.Equal(0, transport.DiscardOutCalls);
        Assert.Equal(0, transport.DiscardInCalls);
        Assert.Equal(TransportSession.OperationResult.Succeeded,
            session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
        session.FinishRetirement();
        Assert.True(session.RetirementComplete);
        Assert.Equal(1, transport.CloseCalls);
        Assert.Equal(1, transport.DisposeCalls);
    }


    [Fact]
    public void Stop_admission_rejects_mediation_but_permits_orderly_shutdown()
    {
        var transport = new FakeSerialTransport();
        var session = new TransportSession(new SingleTransportFactory(transport), new SerialPortSettings("TEST"));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());

        session.StopAdmission();
        Assert.Equal(TransportSession.OperationResult.Rejected, session.GetAvailability(out _));
        Assert.Equal(TransportSession.OperationResult.Rejected, session.WriteBytes(new byte[] { 0x41 }, 0, 1));
        Assert.False(session.IsQuarantined);
        Assert.Equal(0, transport.WriteCalls);
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
        session.FinishRetirement();
        Assert.True(session.RetirementComplete);
        Assert.Equal(1, transport.CloseCalls);
        Assert.Equal(1, transport.DisposeCalls);
    }

    private static TransportSession CreateMediationSession(FakeSerialTransport transport, TimeSpan deadline) =>
        new(new SingleTransportFactory(transport), new SerialPortSettings("TEST"),
            mediationTimeouts: new TransportSession.MediationTimeouts(deadline, deadline, deadline, deadline + deadline));

    [Theory]
    [InlineData("availability")]
    [InlineData("open state")]
    [InlineData("bytes available")]
    [InlineData("RTS state")]
    [InlineData("set RTS")]
    [InlineData("DTR state")]
    [InlineData("set DTR")]
    [InlineData("CTS state")]
    [InlineData("DSR state")]
    [InlineData("DCD state")]
    [InlineData("read")]
    [InlineData("write")]
    public async Task Every_mediation_operation_has_a_quarantine_deadline(string blockedOperation)
    {
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var transport = new FakeSerialTransport();
        var session = CreateMediationSession(transport, TimeSpan.FromSeconds(1));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        transport.BeforeMediationOperation = name =>
        {
            if (name != blockedOperation) return;
            entered.Set();
            gate.Wait();
        };

        var operation = Task.Run(() => blockedOperation switch
        {
            "availability" => session.GetAvailability(out _),
            "open state" => session.GetOpen(out _),
            "bytes available" => session.GetBytesToRead(out _),
            "RTS state" => session.GetRts(out _),
            "set RTS" => session.SetRts(true),
            "DTR state" => session.GetDtr(out _),
            "set DTR" => session.SetDtr(true),
            "CTS state" => session.GetCts(out _),
            "DSR state" => session.GetDsr(out _),
            "DCD state" => session.GetDcd(out _),
            "read" => session.ReadBytes(new byte[1], 0, 1, out _),
            "write" => session.WriteBytes([0x41], 0, 1),
            _ => throw new ArgumentOutOfRangeException(nameof(blockedOperation))
        });
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));
            Assert.Equal(TransportSession.OperationResult.TimedOut, await operation.WaitAsync(TimeSpan.FromSeconds(4)));
            Assert.True(session.IsQuarantined);
            Assert.Equal(TransportSession.OperationResult.Quarantined, session.GetOpen(out _));
            Assert.Equal(TransportSession.OperationResult.Quarantined, session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
            session.FinishRetirement();
            Assert.False(session.RetirementComplete);
            Assert.Equal(0, transport.CloseCalls);
            Assert.Equal(0, transport.DisposeCalls);
        }
        finally { gate.Set(); }
        Assert.True(SpinWait.SpinUntil(() => session.RetirementComplete, TimeSpan.FromSeconds(3)));
        Assert.Equal(0, transport.DisposeCalls);
    }

    [Fact]
    public async Task Quarantine_releases_all_lane_callers_and_waiting_admissions_but_not_native_reservations()
    {
        using var receiveGate = new ManualResetEventSlim(false);
        using var transmitGate = new ManualResetEventSlim(false);
        using var controlGate = new ManualResetEventSlim(false);
        using var controlEntered = new ManualResetEventSlim(false);
        var transport = new FakeSerialTransport { ReadGate = receiveGate, WriteGate = transmitGate };
        var session = CreateMediationSession(transport, TimeSpan.FromSeconds(5));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());

        transport.BeforeMediationOperation = name =>
        {
            if (name != "availability") return;
            controlEntered.Set();
            controlGate.Wait();
        };
        var read = Task.Run(() => session.ReadBytes(new byte[1], 0, 1, out _));
        var write = Task.Run(() => session.WriteBytes([0x41], 0, 1));
        var control = Task.Run(() => session.GetAvailability(out _));
        try
        {
            Assert.True(transport.ReadEntered.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(transport.WriteEntered.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(controlEntered.Wait(TimeSpan.FromSeconds(2)));
            var waiting = Task.Run(() => session.WriteBytes([0x42], 0, 1));

            session.Quarantine("test simultaneous calls");
            var results = await Task.WhenAll(read, write, control, waiting).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.All(results, r => Assert.Equal(TransportSession.OperationResult.Quarantined, r));
            Assert.Equal(1, transport.WriteCalls);
            session.FinishRetirement();
            Assert.False(session.RetirementComplete);

            receiveGate.Set();
            transmitGate.Set();
            Assert.False(session.RetirementComplete); // control is still outstanding
            controlGate.Set();
            Assert.True(SpinWait.SpinUntil(() => session.RetirementComplete, TimeSpan.FromSeconds(3)));
            Assert.Equal(0, transport.CloseCalls);
            Assert.Equal(0, transport.DisposeCalls);
        }
        finally { receiveGate.Set(); transmitGate.Set(); controlGate.Set(); }
    }

    [Fact]
    public async Task Receive_transmit_and_control_use_independent_reusable_execution_threads()
    {
        using var receiveGate = new ManualResetEventSlim(false);
        using var transmitGate = new ManualResetEventSlim(false);
        var transport = new FakeSerialTransport { ReadGate = receiveGate, WriteGate = transmitGate };
        var session = CreateMediationSession(transport, TimeSpan.FromSeconds(5));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        var threads = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        transport.BeforeMediationOperation = name => threads[name] = Environment.CurrentManagedThreadId;
        var read = Task.Run(() => session.ReadBytes(new byte[1], 0, 1, out _));
        var write = Task.Run(() => session.WriteBytes([0x41], 0, 1));
        try
        {
            Assert.True(transport.ReadEntered.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(transport.WriteEntered.Wait(TimeSpan.FromSeconds(2)));
            Assert.Equal(TransportSession.OperationResult.Succeeded, session.GetAvailability(out _));
            Assert.Equal(TransportSession.OperationResult.Succeeded, session.GetOpen(out _));
            Assert.Equal(threads["availability"], threads["open state"]);
            Assert.True(SpinWait.SpinUntil(() => threads.ContainsKey("read") && threads.ContainsKey("write"), TimeSpan.FromSeconds(2)));
            Assert.Equal(3, new[] { threads["read"], threads["write"], threads["availability"] }.Distinct().Count());

            var readThread = threads["read"];
            var writeThread = threads["write"];
            receiveGate.Set(); transmitGate.Set();
            Assert.Equal(TransportSession.OperationResult.Succeeded, await read.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(TransportSession.OperationResult.Succeeded, await write.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(TransportSession.OperationResult.Succeeded, session.GetBytesToRead(out _));
            Assert.Equal(TransportSession.OperationResult.Succeeded, session.WriteBytes([0x42], 0, 1));
            Assert.Equal(readThread, threads["bytes available"]);
            Assert.Equal(writeThread, threads["write"]);
            Assert.Equal(TransportSession.OperationResult.Succeeded, session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
        }
        finally { receiveGate.Set(); transmitGate.Set(); }
    }

    [Fact]
    public async Task Late_read_cannot_modify_the_callers_array()
    {
        using var gate = new ManualResetEventSlim(false);
        var transport = new FakeSerialTransport { ReadGate = gate };
        transport.EnqueueReceived(0x41);
        var session = CreateMediationSession(transport, TimeSpan.FromSeconds(1));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        byte[] buffer = [0x00];
        var read = Task.Run(() =>
        {
            var status = session.ReadBytes(buffer, 0, 1, out var count);
            return (status, count);
        });
        try
        {
            Assert.True(transport.ReadEntered.Wait(TimeSpan.FromSeconds(2)));
            var result = await read.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(TransportSession.OperationResult.TimedOut, result.status);
            Assert.Equal(0, result.count);
            buffer[0] = 0x55;
            session.FinishRetirement();
            gate.Set();
            Assert.True(SpinWait.SpinUntil(() => session.RetirementComplete, TimeSpan.FromSeconds(2)));
            Assert.Equal(0x55, buffer[0]);
        }
        finally { gate.Set(); }
    }

    [Fact]
    public async Task Late_write_uses_its_original_snapshot_not_the_callers_reused_array()
    {
        using var gate = new ManualResetEventSlim(false);
        var transport = new FakeSerialTransport { WriteGate = gate };
        var session = CreateMediationSession(transport, TimeSpan.FromSeconds(1));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        byte[] buffer = [0x00, 0x41, 0x42, 0x00];
        var write = Task.Run(() => session.WriteBytes(buffer, 1, 2));
        try
        {
            Assert.True(transport.WriteEntered.Wait(TimeSpan.FromSeconds(2)));
            Assert.Equal(TransportSession.OperationResult.TimedOut, await write.WaitAsync(TimeSpan.FromSeconds(3)));
            buffer[1] = 0x55;
            buffer[2] = 0x56;
            gate.Set();
            Assert.True(transport.WriteExited.Wait(TimeSpan.FromSeconds(2)));
            Assert.Equal(new byte[] { 0x41, 0x42 }, transport.Writes.Single());
            Assert.Equal(1, transport.WriteCalls);
        }
        finally { gate.Set(); }
    }


    [Fact]
    public async Task Contended_lane_admission_has_its_own_deadline_and_never_starts_a_second_write()
    {
        using var gate = new ManualResetEventSlim(false);
        var transport = new FakeSerialTransport { WriteGate = gate };
        var session = new TransportSession(new SingleTransportFactory(transport), new SerialPortSettings("TEST"),
            mediationTimeouts: new TransportSession.MediationTimeouts(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250)));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        var first = Task.Run(() => session.WriteBytes([0x41], 0, 1));
        try
        {
            Assert.True(transport.WriteEntered.Wait(TimeSpan.FromSeconds(2)));
            var second = Task.Run(() => session.WriteBytes([0x42], 0, 1));
            Assert.Equal(TransportSession.OperationResult.TimedOut, await second.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(TransportSession.OperationResult.Quarantined, await first.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(session.IsQuarantined);
            Assert.Equal(1, transport.WriteCalls);
            Assert.Equal(0, transport.CloseCalls);
        }
        finally { gate.Set(); }
    }


    [Fact]
    public void Returned_serial_timeout_is_an_ordinary_failure_not_a_quarantine_deadline()
    {
        var transport = new FakeSerialTransport();
        var session = CreateMediationSession(transport, TimeSpan.FromSeconds(1));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        transport.WriteException = new TimeoutException("ordinary serial write timeout");
        Assert.Equal(TransportSession.OperationResult.Failed, session.WriteBytes([0x41], 0, 1, out var failure));
        Assert.IsType<TimeoutException>(failure);
        Assert.Same(failure, session.LastFailure);
        Assert.False(session.IsQuarantined);
        transport.WriteException = null;
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.WriteBytes([0x42], 0, 1, out var nextFailure));
        Assert.Null(nextFailure);
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
    }

}
