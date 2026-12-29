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
