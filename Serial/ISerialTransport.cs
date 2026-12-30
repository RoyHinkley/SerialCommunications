using System.IO.Ports;
using System.Text;

namespace SerialCommunications.Serial;

/// <summary>
/// Narrow boundary between TransportSession and the OS serial-port implementation.
/// </summary>
/// <remarks>
/// TransportSession owns the transport instance. Implementations must release their underlying OS resources
/// when disposed. Keeping this boundary small lets lifecycle and recovery behavior be fault-injected in
/// tests without replacing the SerialChannel logic being tested.
/// Event notifications are raised with the ISerialTransport instance as sender so TransportSession can reject
/// delayed notifications from transports that no longer own the active session.
/// </remarks>
internal interface ISerialTransport : IDisposable
{
    event SerialDataReceivedEventHandler? DataReceived;
    event SerialPinChangedEventHandler? PinChanged;
    event Action<SerialLineError>? ErrorReceived;

    /// <summary>True while the configured endpoint is currently enumerated by the operating system.</summary>
    bool IsAvailable { get; }
    bool IsOpen { get; }
    int BytesToRead { get; }
    bool RtsEnable { get; set; }
    bool DtrEnable { get; set; }
    bool CtsHolding { get; }
    bool DsrHolding { get; }
    bool CDHolding { get; }

    void Open();
    void Close();
    void DiscardOutBuffer();
    void DiscardInBuffer();
    int Read(byte[] buffer, int offset, int count);
    void Write(byte[] buffer, int offset, int count);
}

/// <summary>Creates one independently owned serial transport for an acquisition attempt.</summary>
internal interface ISerialTransportFactory
{
    ISerialTransport Create(SerialPortSettings settings);
}

internal sealed class SerialPortTransportFactory : ISerialTransportFactory
{
    public ISerialTransport Create(SerialPortSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new SerialPortTransport(settings);
    }
}

internal sealed class SerialPortTransport : ISerialTransport
{
    private static readonly Encoding Ascii8 = Encoding.Latin1;
    private readonly SerialPort port;
    private readonly string portName;

    public SerialPortTransport(SerialPortSettings settings)
    {
        portName = settings.PortName;
        port = new SerialPort
        {
            PortName = settings.PortName,
            BaudRate = settings.BaudRate,
            Parity = (Parity)settings.Parity,
            DataBits = settings.DataBits,
            StopBits = (StopBits)settings.StopBits,
            Handshake = (Handshake)settings.Handshake,
            DiscardNull = false,
            ReceivedBytesThreshold = 1,
            ReadTimeout = 20,
            WriteTimeout = 20,
            Encoding = Ascii8,
            DtrEnable = settings.DtrEnable
        };

        // When RTS/CTS handshaking is selected, SerialPort owns RTS. Assigning RtsEnable as well is invalid on
        // some implementations and, more importantly, expresses two conflicting owners for the same signal.
        if (settings.Handshake is not SerialHandshake.RequestToSend and not SerialHandshake.RequestToSendXOnXOff)
            port.RtsEnable = settings.RtsEnable;

        port.DataReceived += OnDataReceived;
        port.PinChanged += OnPinChanged;
        port.ErrorReceived += OnErrorReceived;
    }

    public event SerialDataReceivedEventHandler? DataReceived;
    public event SerialPinChangedEventHandler? PinChanged;
    public event Action<SerialLineError>? ErrorReceived;

    private void OnDataReceived(object sender, SerialDataReceivedEventArgs e) => DataReceived?.Invoke(this, e);
    private void OnPinChanged(object sender, SerialPinChangedEventArgs e) => PinChanged?.Invoke(this, e);
    private void OnErrorReceived(object sender, SerialErrorReceivedEventArgs e) => ErrorReceived?.Invoke((SerialLineError)e.EventType);

    public bool IsAvailable => SerialPort.GetPortNames().Contains(portName, StringComparer.OrdinalIgnoreCase);
    public bool IsOpen => port.IsOpen;
    public int BytesToRead => port.BytesToRead;
    public bool RtsEnable { get => port.RtsEnable; set => port.RtsEnable = value; }
    public bool DtrEnable { get => port.DtrEnable; set => port.DtrEnable = value; }
    public bool CtsHolding => port.CtsHolding;
    public bool DsrHolding => port.DsrHolding;
    public bool CDHolding => port.CDHolding;

    public void Open() => port.Open();
    public void Close()
    {
        System.Diagnostics.Debug.WriteLine($"[HANG] {DateTime.UtcNow:O} {portName} before SerialPort.Close; thread={Environment.CurrentManagedThreadId}, background={Thread.CurrentThread.IsBackground}");
        port.Close();
        System.Diagnostics.Debug.WriteLine($"[HANG] {DateTime.UtcNow:O} {portName} after SerialPort.Close; thread={Environment.CurrentManagedThreadId}");
    }
    public void DiscardOutBuffer() => port.DiscardOutBuffer();
    public void DiscardInBuffer() => port.DiscardInBuffer();
    public int Read(byte[] buffer, int offset, int count) => port.Read(buffer, offset, count);
    public void Write(byte[] buffer, int offset, int count) => port.Write(buffer, offset, count);
    public void Dispose()
    {
        port.DataReceived -= OnDataReceived;
        port.PinChanged -= OnPinChanged;
        port.ErrorReceived -= OnErrorReceived;
        port.Dispose();
    }
}
