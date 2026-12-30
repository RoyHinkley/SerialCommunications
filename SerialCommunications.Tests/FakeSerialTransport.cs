using System.IO.Ports;
using System.Reflection;
using SerialCommunications.Serial;

namespace SerialCommunications.Tests;

internal sealed class FakeSerialTransportFactory : ISerialTransportFactory
{
    private readonly object sync = new();
    private readonly Queue<FakeSerialTransport> transports = new();

    public List<FakeSerialTransport> Created { get; } = [];

    public FakeSerialTransport Enqueue()
    {
        var transport = new FakeSerialTransport();
        lock (sync) transports.Enqueue(transport);
        return transport;
    }

    public ISerialTransport Create(SerialPortSettings settings)
    {
        lock (sync)
        {
            var transport = transports.Count > 0 ? transports.Dequeue() : new FakeSerialTransport();
            transport.Settings = settings;
            Created.Add(transport);
            return transport;
        }
    }
}

internal sealed class FakeSerialTransport : ISerialTransport
{
    private readonly object receiveSync = new();
    private readonly object writeSync = new();
    private readonly Queue<byte> receiveBytes = new();
    private readonly List<byte[]> writes = [];
    private readonly ManualResetEventSlim closed = new(false);
    private SerialDataReceivedEventHandler? dataReceived;
    private SerialPinChangedEventHandler? pinChanged;
    private Action<SerialLineError>? errorReceived;

    public SerialPortSettings? Settings { get; set; }
    public Action<string>? BeforeAcquisitionStage { get; set; }
    public Action<string>? BeforeMediationOperation { get; set; }
    public Exception? OpenException { get; set; }
    public Exception? DiscardOutException { get; set; }
    public Exception? DiscardInException { get; set; }
    public Exception? ReadException { get; set; }
    public Exception? WriteException { get; set; }
    public Exception? CloseException { get; set; }
    public Exception? DisposeException { get; set; }
    public bool CloseInterruptsBlockedWrite { get; set; } = true;
    public bool DisposeInterruptsBlockedWrite { get; set; } = true;
    public ManualResetEventSlim OpenEntered { get; } = new(false);
    public ManualResetEventSlim? OpenGate { get; set; }
    public ManualResetEventSlim WriteEntered { get; } = new(false);
    public ManualResetEventSlim WriteExited { get; } = new(false);
    public ManualResetEventSlim? WriteGate { get; set; }
    public ManualResetEventSlim CloseEntered { get; } = new(false);
    public ManualResetEventSlim CloseExited { get; } = new(false);
    public ManualResetEventSlim? CloseGate { get; set; }
    public ManualResetEventSlim ReadEntered { get; } = new(false);
    public ManualResetEventSlim? ReadGate { get; set; }

    public int DiscardOutCalls { get; private set; }
    public int DiscardInCalls { get; private set; }
    public int OpenCalls { get; private set; }
    public int ReadCalls { get; private set; }
    public int WriteCalls { get; private set; }
    public int CloseCalls { get; private set; }
    public int DisposeCalls { get; private set; }
    public int DataReceivedSubscriptions { get; private set; }
    public int PinChangedSubscriptions { get; private set; }
    private volatile bool isAvailable = true, isOpen, rtsEnable, dtrEnable, ctsHolding, dsrHolding, cdHolding;
    public bool IsAvailable { get { BeforeMediationOperation?.Invoke("availability"); return isAvailable; } set => isAvailable = value; }
    public bool IsOpen { get { BeforeMediationOperation?.Invoke("open state"); return isOpen; } private set => isOpen = value; }
    private int bytesToReadQueries;
    public int BytesToReadQueries => Volatile.Read(ref bytesToReadQueries);
    public int BytesToRead
    {
        get
        {
            BeforeMediationOperation?.Invoke("bytes available");
            lock (receiveSync)
            {
                var count = receiveBytes.Count;
                Interlocked.Increment(ref bytesToReadQueries);
                return count;
            }
        }
    }
    public IReadOnlyList<byte[]> Writes { get { lock (writeSync) return writes.Select(w => w.ToArray()).ToArray(); } }
    public bool RtsEnable { get { BeforeMediationOperation?.Invoke("RTS state"); return rtsEnable; } set { BeforeMediationOperation?.Invoke("set RTS"); rtsEnable = value; } }
    public bool DtrEnable { get { BeforeMediationOperation?.Invoke("DTR state"); return dtrEnable; } set { BeforeMediationOperation?.Invoke("set DTR"); dtrEnable = value; } }
    public bool CtsHolding { get { BeforeMediationOperation?.Invoke("CTS state"); return ctsHolding; } set => ctsHolding = value; }
    public bool DsrHolding { get { BeforeMediationOperation?.Invoke("DSR state"); return dsrHolding; } set => dsrHolding = value; }
    public bool CDHolding { get { BeforeMediationOperation?.Invoke("DCD state"); return cdHolding; } set => cdHolding = value; }

    public event SerialDataReceivedEventHandler? DataReceived
    {
        add { BeforeAcquisitionStage?.Invoke("subscribe_data"); dataReceived += value; DataReceivedSubscriptions++; }
        remove { dataReceived -= value; DataReceivedSubscriptions--; }
    }

    public event SerialPinChangedEventHandler? PinChanged
    {
        add { BeforeAcquisitionStage?.Invoke("subscribe_pin"); pinChanged += value; PinChangedSubscriptions++; }
        remove { pinChanged -= value; PinChangedSubscriptions--; }
    }

    public event Action<SerialLineError>? ErrorReceived
    {
        add { BeforeAcquisitionStage?.Invoke("subscribe_error"); errorReceived += value; }
        remove { errorReceived -= value; }
    }

    public void RaiseErrorReceived(SerialLineError error) => errorReceived?.Invoke(error);

    public void EnqueueReceived(params byte[] bytes)
    {
        lock (receiveSync)
            foreach (var value in bytes) receiveBytes.Enqueue(value);
    }

    public void RaiseDataReceived() => dataReceived?.Invoke(this, null!);
    public void RaisePinChanged(SerialPinChange change = SerialPinChange.CtsChanged) => pinChanged?.Invoke(this, CreatePinChangedEventArgs(change));

    public Action CaptureDataReceivedNotification()
    {
        var handlers = dataReceived;
        return () => handlers?.Invoke(this, null!);
    }

    public Action CapturePinChangedNotification(SerialPinChange change = SerialPinChange.CtsChanged)
    {
        var handlers = pinChanged;
        var args = CreatePinChangedEventArgs(change);
        return () => handlers?.Invoke(this, args);
    }

    private static SerialPinChangedEventArgs CreatePinChangedEventArgs(SerialPinChange change)
        => (SerialPinChangedEventArgs)Activator.CreateInstance(
            typeof(SerialPinChangedEventArgs),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: [change],
            culture: null)!;

    public void Open()
    {
        OpenCalls++;
        OpenEntered.Set();
        BeforeAcquisitionStage?.Invoke("open");
        OpenGate?.Wait();
        if (OpenException is not null) throw OpenException;
        closed.Reset();
        IsOpen = true;
    }

    public void Close()
    {
        CloseCalls++;
        CloseEntered.Set();
        try
        {
            CloseGate?.Wait();
            IsOpen = false;
            if (CloseInterruptsBlockedWrite) closed.Set();
            if (CloseException is not null) throw CloseException;
        }
        finally { CloseExited.Set(); }
    }

    public void DiscardOutBuffer()
    {
        BeforeAcquisitionStage?.Invoke("discard_out");
        DiscardOutCalls++;
        if (DiscardOutException is not null) throw DiscardOutException;
    }

    public void DiscardInBuffer()
    {
        BeforeAcquisitionStage?.Invoke("discard_in");
        DiscardInCalls++;
        if (DiscardInException is not null) throw DiscardInException;
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        ReadCalls++;
        ReadEntered.Set();
        BeforeMediationOperation?.Invoke("read");
        ReadGate?.Wait();
        if (ReadException is not null) throw ReadException;
        lock (receiveSync)
        {
            var read = Math.Min(count, receiveBytes.Count);
            for (var i = 0; i < read; i++) buffer[offset + i] = receiveBytes.Dequeue();
            return read;
        }
    }

    public void Write(byte[] buffer, int offset, int count)
    {
        WriteCalls++;
        WriteEntered.Set();
        try
        {
            BeforeMediationOperation?.Invoke("write");
            if (WriteGate is not null)
            {
                var releasedBy = WaitHandle.WaitAny([WriteGate.WaitHandle, closed.WaitHandle]);
                if (releasedBy == 1) throw new IOException("transport closed while write was blocked");
            }
            if (WriteException is not null) throw WriteException;
            if (!isOpen) throw new IOException("transport is closed");
            var written = new byte[count];
            Array.Copy(buffer, offset, written, 0, count);
            lock (writeSync) writes.Add(written);
        }
        finally { WriteExited.Set(); }
    }

    public void Dispose()
    {
        DisposeCalls++;
        IsOpen = false;
        if (DisposeInterruptsBlockedWrite) closed.Set();
        if (DisposeException is not null) throw DisposeException;
    }
}