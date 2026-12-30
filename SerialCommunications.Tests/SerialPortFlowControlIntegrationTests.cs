using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Ports;
using SerialCommunications.Serial;

namespace SerialCommunications.Tests;

/// <summary>
/// Real-transport tests requiring modem-control wiring in addition to TX/RX/GND.
///
/// Wiring for the current cases: peer RTS -> DUT CTS, plus the ordinary TX/RX/GND cross-connect. The peer
/// deliberately controls DUT transmit permission so a SerialChannel write can be held in the OS/driver path.
/// The same tests are intended to run unchanged on Windows and Linux.
/// </summary>
[Collection(SerialHardwareCollection.Name)]
[Trait("Category", "Hardware")]
public sealed class SerialPortFlowControlIntegrationTests
{
    private const int BaudRate = 9600;
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(5);
    // Shutdown has a five-second transport budget, plus bounded worker joins.
    private static readonly TimeSpan TeardownTimeout = TimeSpan.FromSeconds(7);

    // Exercise handshake-owned RTS without trying to configure RTS manually.
    [Fact]
    public void RequestToSend_handshake_connects_without_manual_RTS_conflict()
    {
        var hardware = RequireFlowControlHardware();
        using var peer = OpenPeer(hardware.PeerPort);
        peer.RtsEnable = true;

        using var dut = CreateFlowControlledDut(hardware.DutPort);
        Assert.True(dut.Connect());
        Assert.Equal(SerialConnectionState.Connected, dut.ConnectionState);
        Assert.True(dut.Ready);
    }

    [Fact]
    public void Disconnect_while_hardware_flow_control_blocks_transmit_completes_within_bound()
    {
        var hardware = RequireFlowControlHardware();
        using var peer = OpenPeer(hardware.PeerPort);
        peer.RtsEnable = false;

        using var dut = CreateFlowControlledDut(hardware.DutPort);
        Assert.True(dut.Connect());
        Assert.True(dut.Command(new byte[256 * 1024]));
        // HaveWork establishes outstanding work, not native Write entry.
        Assert.True(SpinWait.SpinUntil(() => dut.HaveWork, OperationTimeout));

        var sw = Stopwatch.StartNew();
        dut.Disconnect();
        sw.Stop();

        Assert.True(sw.Elapsed < TeardownTimeout, $"Disconnect took {sw.Elapsed}.");
        Assert.False(dut.ConnectionRequested);
        Assert.Equal(SerialConnectionState.Disconnected, dut.ConnectionState);
    }

    [Fact]
    public void Dispose_while_hardware_flow_control_blocks_transmit_completes_within_bound()
    {
        var hardware = RequireFlowControlHardware();
        using var peer = OpenPeer(hardware.PeerPort);
        peer.RtsEnable = false;

        var dut = CreateFlowControlledDut(hardware.DutPort);
        dut.SignalsChanged += state => Console.WriteLine($"DUT signals: {state}");
        dut.Error += message => Console.WriteLine($"DUT error: {message}");
        Assert.True(dut.Connect());
        WriteHardwareState("after connect", dut, hardware.PeerPort);

        Assert.True(dut.Command(new byte[256 * 1024]));
        // HaveWork establishes outstanding work, not native Write entry.
        Assert.True(SpinWait.SpinUntil(() => dut.HaveWork, OperationTimeout));
        WriteHardwareState("before dispose", dut, hardware.PeerPort);

        var sw = Stopwatch.StartNew();
        dut.Dispose();
        sw.Stop();

        WriteHardwareState("after dispose", dut, hardware.PeerPort);
        Assert.True(sw.Elapsed < TeardownTimeout, $"Dispose took {sw.Elapsed}.");
    }

    /// <summary>
    /// Correlates a flow-controlled write with bounded teardown. The operation Starting
    /// observation is at the managed transport boundary, not proof of native Write entry.
    /// Run in isolation, and repeat without replugging the DUT only if the first run leaves it usable.
    /// </summary>
    [Fact]
    public async Task Diagnose_flow_controlled_write_and_shutdown()
    {
        if (Environment.GetEnvironmentVariable("SERIAL_TEST_BLOCKED_WRITE_DIAGNOSTIC") != "1")
            Assert.Skip("Set SERIAL_TEST_BLOCKED_WRITE_DIAGNOSTIC=1 for the isolated blocked-write diagnostic test.");

        var hardware = RequireFlowControlHardware();
        var peer = OpenPeer(hardware.PeerPort);
        try
        {
            peer.RtsEnable = false;

            var dut = CreateFlowControlledDut(hardware.DutPort);
            var observations = new ConcurrentQueue<TraceRecord>();
            var signals = new TaskCompletionSource<SerialSignalState>(TaskCreationOptions.RunContinuationsAsynchronously);
            var writeStarted = new TaskCompletionSource<TraceRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Observe(TraceRecord record)
            {
                observations.Enqueue(record);
                if (record.Observation is SignalStateTrace signal)
                    signals.TrySetResult(signal.State);
                if (record.Observation is TransportOperationTrace { Operation: "write", Stage: TransportOperationStage.Starting })
                    writeStarted.TrySetResult(record);
            }

            dut.Trace += Observe;
            dut.Error += Observe;
            Task<TransmissionResult>? command = null;
            TraceRecord? start = null;
            TimeSpan shutdownElapsed = default;
            try
            {
                Assert.True(dut.Connect());
                var initial = await signals.Task.WaitAsync(OperationTimeout);
                Console.Error.WriteLine($"*** FLOW DIAGNOSTIC: {hardware.DutPort} initial signals: {initial}; {hardware.PeerPort} RTS commanded low.");
                Assert.False(initial.Cts, "Invalid test setup: DUT CTS was not observed low.");
                Assert.Null(initial.Rts);

                Console.Error.WriteLine("*** FLOW DIAGNOSTIC: submitting 256 KiB; waiting for managed write start before requesting disposal.");
                command = dut.CommandAsync(new byte[256 * 1024]);
                start = await writeStarted.Task.WaitAsync(OperationTimeout);
            }
            finally
            {
                // Do not wait for the write to complete, or perform any synchronous driver query.
                // We may already have missed the write's return because notification delivery is asynchronous.
                var shutdownRequestedUtc = DateTime.UtcNow;
                var completedAtRequest = command?.IsCompleted;
                var sw = Stopwatch.StartNew();
                var disposalReturned = false;
                try { dut.Dispose(); disposalReturned = true; }
                finally
                {
                    sw.Stop();
                    shutdownElapsed = sw.Elapsed;
                    Console.Error.WriteLine($"*** FLOW DIAGNOSTIC: Dispose requested {shutdownRequestedUtc:O}; elapsed={shutdownElapsed.TotalMilliseconds:F1} ms, returned normally={disposalReturned}; command completed at request={completedAtRequest?.ToString() ?? "not submitted"}.");
                    if (start is not null)
                        Console.Error.WriteLine($"*** FLOW DIAGNOSTIC: managed write start to Dispose request: {(shutdownRequestedUtc - start.TimestampUtc).TotalMilliseconds:F3} ms (observation timestamps).");
                    try { await dut.NotificationDeliveryCompleted.WaitAsync(OperationTimeout); }
                    finally
                    {
                        foreach (var record in observations)
                            WriteDiagnosticObservation(record);
                    }
                }
            }

            var result = await command!.WaitAsync(OperationTimeout);
            Console.Error.WriteLine($"*** FLOW DIAGNOSTIC: command outcome={result.Status}; write requested={result.WriteRequested}; failure={result.Failure}");
            Assert.True(shutdownElapsed < TeardownTimeout, $"Dispose took {shutdownElapsed}.");
            Assert.False(dut.ConnectionRequested);
            Assert.True(result.WriteRequested);
            Assert.NotEqual(TransmissionStatus.Rejected, result.Status);

            // A bounded, explicitly diagnosed quarantine is a valid outcome of this investigation.
            // If no quarantine occurred, each guarded shutdown stage must have returned or faulted.
            var quarantined = observations.Any(r => r.Observation is TransportQuarantineTrace);
            if (!quarantined)
            {
                foreach (var name in new[] { "close", "dispose" })
                    Assert.Contains(observations, r => r.Observation is TransportOperationTrace operation &&
                        operation.Operation == name && operation.Stage is TransportOperationStage.Returned or TransportOperationStage.Faulted);
            }
            Console.Error.WriteLine($"*** FLOW DIAGNOSTIC: quarantine observed={quarantined}; no assertion of OS handle release after quarantine.");
        }
        finally
        {
            Debug.WriteLine($"[HANG] {DateTime.UtcNow:O} before peer Dispose; thread={Environment.CurrentManagedThreadId}, background={Thread.CurrentThread.IsBackground}");
            peer.Dispose();
            Debug.WriteLine($"[HANG] {DateTime.UtcNow:O} after peer Dispose; thread={Environment.CurrentManagedThreadId}");
        }
        Debug.WriteLine($"[HANG] {DateTime.UtcNow:O} test method returning; thread={Environment.CurrentManagedThreadId}");
    }

    private static void WriteDiagnosticObservation(TraceRecord record)
    {
        // Never expand the 256 KiB frame into a diagnostic string. Print the structured timing
        // and outcome evidence, including operation-specific returned exceptions.
        var description = record.Observation switch
        {
            CommandTrace command => $"command: accepted={command.Accepted}, bytes={command.PayloadBytes.Length}, rejection={command.RejectionReason}",
            WriteAttemptTrace attempt => $"write authorized: bytes={attempt.Bytes.Length}, offset={attempt.Offset}, frame length={attempt.FrameLength}",
            TransmittedFrameTrace frame => $"frame written: bytes={frame.WireBytes.Length}",
            AcquiredBytesTrace acquisition => $"bytes acquired: {acquisition.Bytes.Length}",
            TransportOperationTrace operation => $"transport {operation.Operation}: {operation.Stage}, budget={operation.Deadline.TotalMilliseconds:F1} ms, elapsed={operation.Elapsed.TotalMilliseconds:F3} ms, failure={operation.Failure}",
            TransportQuarantineTrace quarantine => $"QUARANTINE: operation={quarantine.Operation}, budget={quarantine.Deadline?.TotalMilliseconds} ms, reason={quarantine.Reason}",
            ReceivedFrameTrace receive => $"received candidate: bytes={receive.Data.WireBytes.Length}, suppressed={receive.Suppressed}",
            _ => record.ToString()
        };
        Console.Error.WriteLine($"{record.TimestampUtc:O} {description}");
    }

    private static void WriteHardwareState(string stage, SerialChannel dut, string peerName)
    {
        // Use only managed channel observations. Querying a driver for diagnostics
        // can itself block, especially after a failed teardown.
        var message = $"*** SERIAL FLOW STATE [{stage}]: peer={peerName} (RTS commanded low); " +
            $"DUT={dut.PortSettings.PortName}, state={dut.ConnectionState}, " +
            $"requested={dut.ConnectionRequested}, ready={dut.Ready}, work={dut.HaveWork}, " +
            $"bytesReceived={dut.Telemetry.BytesReceived}, messagesTransmitted={dut.Telemetry.MessagesTransmitted}";
        Debug.WriteLine(message);
        Console.WriteLine(message);
    }

    private static HardwarePair RequireFlowControlHardware()
    {
        var enabled = Environment.GetEnvironmentVariable("SERIAL_TEST_RTS_CTS");
        if (!string.Equals(enabled, "1", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(enabled, "true", StringComparison.OrdinalIgnoreCase))
            Assert.Skip("Set SERIAL_TEST_RTS_CTS=1 to run real serial flow-control integration tests.");

        var dut = Environment.GetEnvironmentVariable("SERIAL_TEST_DUT_PORT");
        var peer = Environment.GetEnvironmentVariable("SERIAL_TEST_PEER_PORT");
        if (string.IsNullOrWhiteSpace(dut) || string.IsNullOrWhiteSpace(peer))
            Assert.Skip("Set SERIAL_TEST_DUT_PORT and SERIAL_TEST_PEER_PORT to run real serial flow-control integration tests.");
        return new HardwarePair(dut!, peer!);
    }

    private static SerialChannel CreateFlowControlledDut(string portName) => new(new SerialPortSettings(
        portName,
        BaudRate,
        SerialParity.None,
        8,
        SerialStopBits.One,
        SerialHandshake.RequestToSend))
    {
        MaximumMillisecondsSilenceInMessage = 20,
        MillisecondsBetweenMessages = -1,
        MillisecondsBetweenBytes = -1
    };

    private static SerialPort OpenPeer(string portName)
    {
        var port = new SerialPort(portName, BaudRate, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            ReadTimeout = (int)OperationTimeout.TotalMilliseconds,
            WriteTimeout = (int)OperationTimeout.TotalMilliseconds,
            RtsEnable = true
        };
        port.Open();
        port.DiscardInBuffer();
        port.DiscardOutBuffer();
        return port;
    }

    private sealed record HardwarePair(string DutPort, string PeerPort);
}
