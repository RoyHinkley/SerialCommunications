using System.Collections.Concurrent;
using SerialCommunications.Serial;

namespace SerialCommunications.Tests;

public sealed class SerialChannelSemanticsTests
{
    [Fact]
    public void Command_while_disconnected_is_rejected_without_being_staged_for_next_session()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var channel = new SerialChannel(new SerialPortSettings("TEST", 115200), factory);

        Assert.False(channel.Command(new byte[] { 0x41 }));
        Assert.False(channel.HaveWork);

        Assert.True(channel.Connect());
        Thread.Sleep(25);

        Assert.Equal(0, transport.WriteCalls);
        Assert.False(channel.HaveWork);
    }

    [Fact]
    public void Command_while_unavailable_is_rejected_without_being_staged_for_recovery_session()
    {
        var factory = new FakeSerialTransportFactory();
        var failed = factory.Enqueue();
        failed.OpenException = new IOException("missing");
        var replacement = factory.Enqueue();
        using var channel = new SerialChannel(new SerialPortSettings("TEST", 115200), factory)
        {
            RecoveryPolicy = new SerialRecoveryPolicy(TimeSpan.FromMilliseconds(20))
        };

        Assert.False(channel.Connect());
        Assert.Equal(SerialConnectionState.Unavailable, channel.ConnectionState);
        Assert.False(channel.Command(new byte[] { 0x41 }));
        Assert.False(channel.HaveWork);

        Assert.True(SpinWait.SpinUntil(
            () => channel.ConnectionState == SerialConnectionState.Connected,
            TimeSpan.FromSeconds(2)));
        Thread.Sleep(25);

        Assert.Equal(0, replacement.WriteCalls);
        Assert.False(channel.HaveWork);
    }

    [Fact]
    public void Transmit_work_survives_queue_to_worker_handoff_and_stops_admission_on_retirement()
    {
        var factory = new FakeSerialTransportFactory();
        factory.Enqueue();
        var transport = new TransportSession(factory, new SerialPortSettings("TEST"));
        Assert.Equal(TransportSession.OperationResult.Succeeded, transport.Acquire());
        using var session = new SerialChannel.TxSession(transport, SerialProtocolSettings.None());
        try
        {
            Assert.False(session.HaveWork);
            Assert.True(session.TryEnqueue(new byte[] { 0x41 }));
            Assert.True(session.HaveWork);

            // The queue is now empty, but the worker owns the command and has not completed it.
            Assert.Equal(new byte[] { 0x41 }, session.TakeNext());
            Assert.Null(session.TakeNext());
            Assert.True(session.HaveWork);

            Assert.True(session.TryEnqueue(new byte[] { 0x42 }));
            Assert.True(session.TryBeginWrite());
            session.CompleteCommand(TransmissionStatus.Written);
            Assert.True(session.HaveWork);
            Assert.Equal(new byte[] { 0x42 }, session.TakeNext());
            Assert.True(session.HaveWork);
            Assert.True(session.TryBeginWrite());
            session.CompleteCommand(TransmissionStatus.Written);
            Assert.False(session.HaveWork);

            Assert.True(session.TryEnqueue(new byte[] { 0x43 }));
            Assert.NotNull(session.TakeNext());
            Assert.True(session.TryEnqueue(new byte[] { 0x44 }));
            session.Stop();
            Assert.False(session.HaveWork);
            Assert.False(session.TryEnqueue(new byte[] { 0x45 }));
            Assert.Null(session.TakeNext());
            session.CompleteCommand(TransmissionStatus.Written); // A late completion cannot revive abandoned work.
            Assert.False(session.HaveWork);
            session.Dispose();
            Assert.False(session.TryEnqueue(new byte[] { 0x46 }));
            session.WaitForIdle(); // A late waiter must not access disposed handles.
        }
        finally
        {
            session.Stop();
            transport.Shutdown(TimeSpan.FromSeconds(2), _ => { });
            transport.FinishRetirement();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Idle_wait_observes_all_admitted_work_until_last_write_completes(bool bytePaced)
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var firstEntered = new ManualResetEventSlim(false);
        using var secondEntered = new ManualResetEventSlim(false);
        using var firstGate = new ManualResetEventSlim(false);
        using var secondGate = new ManualResetEventSlim(false);
        var writeCount = 0;
        transport.BeforeMediationOperation = name =>
        {
            if (name != "write") return;
            if (Interlocked.Increment(ref writeCount) == 1)
            {
                firstEntered.Set();
                firstGate.Wait();
            }
            else
            {
                secondEntered.Set();
                secondGate.Wait();
            }
        };
        var deadlines = new TransportSession.MediationTimeouts(
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        using var channel = new SerialChannel(new SerialPortSettings("TEST"), factory, mediationTimeouts: deadlines)
        {
            MillisecondsBetweenBytes = bytePaced ? 0 : -1
        };
        Assert.True(channel.Connect());
        try
        {
            Assert.True(channel.Command(bytePaced ? new byte[] { 0x41, 0x42 } : new byte[] { 0x41 }));
            Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(2)));
            if (!bytePaced) Assert.True(channel.Command(new byte[] { 0x42 }));
            Assert.True(channel.HaveWork);
            Assert.True(channel.Busy);
            Assert.False(channel.Free);

            var idle = Task.Run(channel.WaitForIdle);
            firstGate.Set();
            Assert.True(secondEntered.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(channel.HaveWork);
            Assert.True(channel.Busy);
            Assert.False(channel.Free);
            Assert.False(idle.IsCompleted);
            Assert.Equal(bytePaced ? 0 : 1, channel.Telemetry.MessagesTransmitted);

            secondGate.Set();
            await idle.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(channel.HaveWork);
            Assert.False(channel.Busy);
            Assert.True(channel.Free);
            Assert.Equal(bytePaced ? 1 : 2, channel.Telemetry.MessagesTransmitted);
            Assert.Equal(2, transport.WriteCalls);
        }
        finally
        {
            firstGate.Set();
            secondGate.Set();
        }
    }

    [Fact]
    public void Suppressed_invalid_message_still_counts_as_received()
    {
        var options = TestCrc();
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var channel = new SerialChannel(new SerialChannelConfiguration(new SerialPortSettings("TEST", 115200))
        {
            ProtocolSettings = SerialProtocolSettings.Crc16(options, suppressInvalidMessages: true),
            MaximumMillisecondsSilenceInMessage = 5
        }, factory);
        var delivered = 0;
        channel.DataReceived += _ => Interlocked.Increment(ref delivered);
        Assert.True(channel.Connect());

        var wire = new Crc(options).Append(new byte[] { 0x10, 0x20, 0x30 });
        wire[^1] ^= 0x01;
        transport.EnqueueReceived(wire);
        transport.RaiseDataReceived();

        Assert.True(SpinWait.SpinUntil(() => channel.Telemetry.CheckFailures == 1, TimeSpan.FromSeconds(2)));
        Assert.Equal(1, channel.Telemetry.MessagesReceived);
        Assert.Equal(0, Volatile.Read(ref delivered));
    }

    [Fact]
    public void Receive_diagnostics_are_not_delayed_or_discarded_by_a_blocked_data_subscriber()
    {
        var settings = SerialProtocolSettings.Crc16(TestCrc(), FrameLayout.PEC, end: new byte[] { 0x03 },
            suppressInvalidMessages: true);
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var channel = new SerialChannel(new SerialChannelConfiguration(new SerialPortSettings("TEST"))
        {
            ProtocolSettings = settings
        }, factory);
        var records = new ConcurrentQueue<TraceRecord>();
        var traces = new ConcurrentQueue<string>();
        var errors = new ConcurrentQueue<string>();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = 0;
        channel.Trace += record => { records.Enqueue(record); traces.Enqueue(record.ToString()); };
        channel.Error += record => { records.Enqueue(record); errors.Enqueue(record.ToString()); };
        channel.DataReceived += _ =>
        {
            Interlocked.Increment(ref delivered);
            if (entered.TrySetResult(true)) release.Task.GetAwaiter().GetResult();
        };

        try
        {
            Assert.True(channel.Connect());
            transport.EnqueueReceived(settings.EncodeFrame([0x41]));
            transport.RaiseDataReceived();
            Assert.True(entered.Task.Wait(TimeSpan.FromSeconds(2)));

            // Subsequent acquisitions must continue to diagnose messages even though delivery is blocked.
            // Editing settings for a future acquisition must not mislabel the active endpoint.
            channel.PortSettings = new SerialPortSettings("FUTURE");
            var valid = settings.EncodeFrame([0x42]);
            var invalid = settings.EncodeFrame([0x43]);
            invalid[^1] ^= 1;
            transport.EnqueueReceived([.. valid, .. invalid]);
            transport.RaiseDataReceived();

            Assert.True(SpinWait.SpinUntil(() =>
                traces.Any(entry => entry.StartsWith("SerialChannel @TEST Receive message:", StringComparison.Ordinal) &&
                    entry.EndsWith($"wire bytes {BinaryDataFormatter.ToHexBytes(valid)}", StringComparison.Ordinal)) &&
                errors.Any(entry => entry.StartsWith("SerialChannel @TEST ERROR: Receive check failed:", StringComparison.Ordinal) &&
                    entry.Contains($"wire bytes {BinaryDataFormatter.ToHexBytes(invalid)},", StringComparison.Ordinal) &&
                    entry.EndsWith("delivery suppressed.", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(2)));
            Assert.Contains(traces, entry => entry.StartsWith("SerialChannel @TEST Acquired:", StringComparison.Ordinal) &&
                entry.EndsWith(BinaryDataFormatter.ToHexBytes([.. valid, .. invalid]), StringComparison.Ordinal));
            var invalidRecord = Assert.Single(records.Where(r => r.Observation is ReceivedFrameTrace { Suppressed: true }));
            Assert.True(invalidRecord.IsError);
            Assert.Equal("TEST", invalidRecord.EndpointName);
            var candidate = Assert.IsType<ReceivedFrameTrace>(invalidRecord.Observation);
            Assert.False(candidate.Data.CheckValid);
            Assert.True(candidate.Data.FramingValid);
            Assert.Equal(invalid, candidate.Data.WireBytes.ToArray());
            Assert.Equal(3, channel.Telemetry.MessagesReceived);
            Assert.Equal(1, channel.Telemetry.CheckFailures);
            Assert.Equal(1, Volatile.Read(ref delivered));
            Assert.True(channel.Disconnect());
            Assert.Equal(1, Volatile.Read(ref delivered));
        }
        finally { release.TrySetResult(true); }
    }

    [Fact]
    public async Task Typed_transmit_diagnostics_retain_frame_and_source_time_while_delivery_is_blocked()
    {
        var settings = SerialProtocolSettings.Crc16(TestCrc(), FrameLayout.SPEC, start: [0x02], end: [0x03]);
        var factory = new FakeSerialTransportFactory();
        factory.Enqueue();
        using var channel = new SerialChannel(new SerialChannelConfiguration(new SerialPortSettings("TEST"))
        {
            ProtocolSettings = settings
        }, factory);
        var records = new ConcurrentQueue<TraceRecord>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.Trace += record =>
        {
            records.Enqueue(record);
            if (record.Observation is CommandTrace { Accepted: true })
            {
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
        };
        byte[] payload = [0x41, 0x42];
        var expected = settings.EncodeFrame(payload);
        DateTime beforeRelease;
        try
        {
            Assert.True(channel.Connect());
            var submission = channel.CommandAsync(payload);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(TransmissionStatus.Written, (await submission.WaitAsync(TimeSpan.FromSeconds(2))).Status);
            beforeRelease = DateTime.UtcNow;
            channel.PortSettings = new SerialPortSettings("FUTURE");
        }
        finally { release.TrySetResult(); }
        Assert.True(SpinWait.SpinUntil(() => records.Any(r => r.Observation is TransmittedFrameTrace), TimeSpan.FromSeconds(2)));
        var record = Assert.Single(records.Where(r => r.Observation is TransmittedFrameTrace));
        var frame = Assert.IsType<TransmittedFrameTrace>(record.Observation);
        Assert.Equal("TEST", record.EndpointName);
        Assert.Equal(TraceCategory.Transmit, record.Category);
        Assert.Equal(TraceFlags.None, record.Flags);
        Assert.False(record.IsError);
        Assert.Equal(DateTimeKind.Utc, record.TimestampUtc.Kind);
        Assert.True(record.TimestampUtc <= beforeRelease);
        Assert.Equal(expected, frame.WireBytes.ToArray());
        Assert.Equal(new byte[] { 0x02 }, frame.PrefixBytes.ToArray());
        Assert.Equal(payload, frame.PayloadBytes.ToArray());
        Assert.Equal(expected[3..], frame.SuffixBytes.ToArray());
        var attempt = Assert.IsType<WriteAttemptTrace>(Assert.Single(records.Where(r => r.Observation is WriteAttemptTrace)).Observation);
        Assert.Equal(expected, attempt.Bytes.ToArray());
        Assert.Equal(0, attempt.Offset);
        Assert.Equal(expected.Length, attempt.FrameLength);
        Assert.False(attempt.BytePaced);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Incomplete_framing_is_reported_as_such_with_exact_bytes(bool withCheck)
    {
        var settings = withCheck
            ? SerialProtocolSettings.Crc16(TestCrc(), FrameLayout.PEC, end: new byte[] { 0x03 })
            : SerialProtocolSettings.None(FrameLayout.PE, end: new byte[] { 0x03 });
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var channel = new SerialChannel(new SerialChannelConfiguration(new SerialPortSettings("TEST"))
        {
            ProtocolSettings = settings,
            MaximumMillisecondsSilenceInMessage = 5
        }, factory);
        var errors = new ConcurrentQueue<string>();
        var received = new TaskCompletionSource<ReceivedData>(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.Error += record => errors.Enqueue(record.ToString());
        channel.DataReceived += data => received.TrySetResult(data);
        Assert.True(channel.Connect());

        byte[] partial = [0x41, 0x42];
        transport.EnqueueReceived(partial);
        transport.RaiseDataReceived();
        Assert.True(SpinWait.SpinUntil(() => errors.Any(entry =>
            entry.Contains("Receive framing failed: wire bytes 41 42", StringComparison.Ordinal)), TimeSpan.FromSeconds(2)));
        Assert.True(received.Task.Wait(TimeSpan.FromSeconds(2)));
        Assert.False(received.Task.Result.FramingValid);
        Assert.Equal(partial, received.Task.Result.WireBytes.ToArray());
        Assert.Equal(withCheck ? (bool?)false : null, received.Task.Result.CheckValid);
        Assert.Equal(withCheck ? 1 : 0, channel.Telemetry.CheckFailures);
        Assert.DoesNotContain(errors, entry => entry.Contains("Receive check failed:", StringComparison.Ordinal));
    }

    [Fact]
    public void Crc_check_is_applied_to_transmitted_message()
    {
        var options = TestCrc();
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var channel = new SerialChannel(new SerialChannelConfiguration(new SerialPortSettings("TEST", 115200))
        {
            ProtocolSettings = SerialProtocolSettings.Crc16(options)
        }, factory);
        var traces = new ConcurrentQueue<string>();
        channel.Trace += record => traces.Enqueue(record.ToString());
        Assert.True(channel.Connect());

        var payload = new byte[] { 0x10, 0x20, 0x31 };
        var expected = new Crc(options).Append(payload);
        Assert.True(channel.Command(payload));

        Assert.True(SpinWait.SpinUntil(() => channel.Telemetry.MessagesTransmitted == 1, TimeSpan.FromSeconds(2)));
        Assert.Equal(expected, transport.Writes.Single());
        Assert.True(SpinWait.SpinUntil(() => traces.Any(entry => entry.Contains($"Transmit: {BinaryDataFormatter.ToHexBytes(expected)}", StringComparison.Ordinal)), TimeSpan.FromSeconds(2)));
        Assert.Contains(traces, entry => entry.Contains("Transmit frame attempt (", StringComparison.Ordinal) &&
            entry.EndsWith($"ms since last): {BinaryDataFormatter.ToHexBytes(expected)}", StringComparison.Ordinal));
    }

    [Fact]
    public void Telemetry_reset_clears_measurements_without_affecting_channel_operation()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var channel = new SerialChannel(new SerialPortSettings("TEST", 115200), factory);
        Assert.True(channel.Connect());

        Assert.True(channel.Command(new byte[] { 0x41 }));
        transport.EnqueueReceived(0x42);
        transport.RaiseDataReceived();
        Assert.True(SpinWait.SpinUntil(() =>
            channel.Telemetry.MessagesTransmitted == 1 && channel.Telemetry.MessagesReceived == 1,
            TimeSpan.FromSeconds(2)));
        Assert.True(channel.Telemetry.BytesReceived > 0);
        Assert.True(channel.Telemetry.ReceiveNotifications > 0);

        channel.Telemetry.Reset();

        Assert.Equal(0, channel.Telemetry.BytesReceived);
        Assert.Equal(0, channel.Telemetry.MessagesReceived);
        Assert.Equal(0, channel.Telemetry.MessagesTransmitted);
        Assert.Equal(0, channel.Telemetry.CheckFailures);
        Assert.Equal(0, channel.Telemetry.ReceiveNotifications);
        Assert.Equal(0, channel.Telemetry.RecoveryAttempts);
        Assert.Equal(0, channel.Telemetry.SuccessfulRecoveries);
        Assert.Equal(SerialConnectionState.Connected, channel.ConnectionState);
        Assert.True(channel.Ready);

        Assert.True(channel.Command(new byte[] { 0x43 }));
        Assert.True(SpinWait.SpinUntil(() => channel.Telemetry.MessagesTransmitted == 1, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void Successful_transmission_is_counted_and_traced_after_write()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        using var channel = new SerialChannel(new SerialPortSettings("TEST", 115200), factory);
        var traces = new ConcurrentQueue<string>();
        channel.Trace += record => traces.Enqueue(record.ToString());
        Assert.True(channel.Connect());

        Assert.True(channel.Command(new byte[] { 0x41, 0x42 }));

        Assert.True(SpinWait.SpinUntil(() => channel.Telemetry.MessagesTransmitted == 1, TimeSpan.FromSeconds(2)));
        Assert.True(SpinWait.SpinUntil(() => traces.Any(entry => entry.Contains("Transmit: 41 42", StringComparison.Ordinal)), TimeSpan.FromSeconds(2)));
        Assert.Equal(1, transport.WriteCalls);
    }

    [Fact]
    public async Task Persistently_failed_writes_finish_without_retry_or_success_telemetry()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        transport.WriteException = new IOException("write failed");
        using var channel = new SerialChannel(new SerialPortSettings("TEST", 115200), factory);
        var traces = new ConcurrentQueue<string>();
        channel.Trace += record => traces.Enqueue(record.ToString());
        var errors = new ConcurrentQueue<string>();
        channel.Error += record => errors.Enqueue(record.ToString());
        Assert.True(channel.Connect());

        Assert.True(channel.Command(new byte[] { 0x41, 0x42 }));
        Assert.True(channel.Command(new byte[] { 0x43, 0x44 }));
        await Task.Run(channel.WaitForIdle).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(2, transport.WriteCalls);
        Assert.Empty(transport.Writes);
        Assert.False(channel.HaveWork);
        Assert.True(channel.Free);
        Assert.True(channel.Ready);
        Assert.Equal(0, channel.Telemetry.MessagesTransmitted);
        Assert.True(SpinWait.SpinUntil(() => errors.Count(entry =>
            entry.Contains("command abandoned without retry", StringComparison.Ordinal)) == 2, TimeSpan.FromSeconds(2)));
        Assert.All(errors, error =>
        {
            Assert.Contains("write failed", error);
            Assert.DoesNotContain(error, traces);
        });
        Assert.DoesNotContain(traces, entry => entry.Contains("Transmit: ", StringComparison.Ordinal));

        // Any retry is a new, explicit command from the consumer.
        transport.WriteException = null;
        Assert.True(channel.Command(new byte[] { 0x41, 0x42 }));
        await Task.Run(channel.WaitForIdle).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(3, transport.WriteCalls);
        Assert.Equal(new byte[] { 0x41, 0x42 }, Assert.Single(transport.Writes));
        Assert.Equal(1, channel.Telemetry.MessagesTransmitted);
        Assert.Single(factory.Created);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Returned_write_timeout_abandons_failed_frame_and_preserves_later_queued_command(bool bytePaced)
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        var failingWriteEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFailure = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        transport.BeforeMediationOperation = name =>
        {
            if (name != "write" || Interlocked.Increment(ref calls) != (bytePaced ? 2 : 1)) return;
            failingWriteEntered.TrySetResult(true);
            releaseFailure.Task.GetAwaiter().GetResult();
            throw new TimeoutException("ordinary serial write timeout");
        };
        var deadlines = new TransportSession.MediationTimeouts(
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        using var channel = new SerialChannel(new SerialPortSettings("TEST"), factory, mediationTimeouts: deadlines)
        {
            MillisecondsBetweenBytes = bytePaced ? 0 : -1
        };
        var errors = new ConcurrentQueue<string>();
        var traces = new ConcurrentQueue<string>();
        channel.Error += record => errors.Enqueue(record.ToString());
        channel.Trace += record => traces.Enqueue(record.ToString());
        Assert.True(channel.Connect());

        try
        {
            var failed = channel.CommandAsync(new byte[] { 0x41, 0x42, 0x43 });
            await failingWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            // The failed attempt's diagnostic must already be available while the write is outstanding.
            var attemptKind = bytePaced ? "Transmit byte attempt (" : "Transmit frame attempt (";
            var attemptedBytes = bytePaced ? "42" : "41 42 43";
            Assert.True(SpinWait.SpinUntil(() => traces.Any(entry =>
                entry.Contains(attemptKind, StringComparison.Ordinal) &&
                entry.EndsWith($"ms since last): {attemptedBytes}", StringComparison.Ordinal)), TimeSpan.FromSeconds(2)));
            Assert.Empty(errors);
            Assert.DoesNotContain(traces, entry => entry.Contains("Transmit: ", StringComparison.Ordinal));
            var following = channel.CommandAsync(new byte[] { 0x51, 0x52 });
            Assert.True(channel.HaveWork);

            releaseFailure.TrySetResult(true);
            var failedResult = await failed.WaitAsync(TimeSpan.FromSeconds(2));
            var followingResult = await following.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(TransmissionStatus.Failed, failedResult.Status);
            Assert.True(failedResult.WriteRequested);
            Assert.IsType<TimeoutException>(failedResult.Failure?.InnerException);
            Assert.Equal(new TransmissionResult(TransmissionStatus.Written, true), followingResult);
            await Task.Run(channel.WaitForIdle).WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(channel.HaveWork);
            Assert.True(channel.Ready);
            Assert.Equal(SerialConnectionState.Connected, channel.ConnectionState);
            Assert.Single(factory.Created);
            Assert.Equal(1, channel.Telemetry.MessagesTransmitted);
            Assert.Equal(bytePaced ? 4 : 2, transport.WriteCalls);

            if (bytePaced)
            {
                Assert.Collection(transport.Writes,
                    write => Assert.Equal(new byte[] { 0x41 }, write),
                    write => Assert.Equal(new byte[] { 0x51 }, write),
                    write => Assert.Equal(new byte[] { 0x52 }, write));
            }
            else Assert.Equal(new byte[] { 0x51, 0x52 }, Assert.Single(transport.Writes));

            Assert.True(SpinWait.SpinUntil(() => traces.Any(entry =>
                entry.Contains("Transmit: 51 52", StringComparison.Ordinal)), TimeSpan.FromSeconds(2)));
            var error = Assert.Single(errors);
            Assert.Contains("command abandoned without retry", error);
            Assert.Contains("ordinary serial write timeout", error);
            Assert.Contains($"byte offset {(bytePaced ? 1 : 0)} of 3", error);
            Assert.DoesNotContain(traces, entry => entry.Contains("Transmit: 41 42 43", StringComparison.Ordinal));
        }
        finally { releaseFailure.TrySetResult(true); }
    }

    [Fact]
    public void Subscriber_exception_is_diagnostic_detail_not_channel_error()
    {
        var factory = new FakeSerialTransportFactory();
        factory.Enqueue();
        using var channel = new SerialChannel(new SerialPortSettings("TEST", 115200), factory);
        var errors = new ConcurrentQueue<string>();
        var traces = new ConcurrentQueue<(string Message, TraceFlags Flags)>();
        channel.Error += record => errors.Enqueue(record.ToString());
        channel.Trace += record => traces.Enqueue((record.ToString(), record.Flags));
        channel.Connected += (_, _) => throw new InvalidOperationException("consumer bug");
        var connected = 0;
        channel.Connected += (_, _) => Interlocked.Increment(ref connected);

        Assert.True(channel.Connect());

        Assert.True(SpinWait.SpinUntil(() => traces.Any(entry =>
            entry.Flags.HasFlag(TraceFlags.Detail) &&
            entry.Message.Contains("Connected subscriber exception", StringComparison.Ordinal)), TimeSpan.FromSeconds(2)));
        Assert.Equal(1, Volatile.Read(ref connected));
        Assert.Empty(errors);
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
