using SerialCommunications.Serial;
using SerialCommunications.Serial.Protocol;

namespace SerialCommunications.Tests;

public sealed class SerialMessagePipelineTests
{
    [Fact]
    public async Task Raw_read_observation_precedes_decoder_gate_and_survives_its_timeout()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        var session = new TransportSession(factory, new SerialPortSettings("TEST"));
        Assert.Equal(TransportSession.OperationResult.Succeeded, session.Acquire());
        var settings = SerialProtocolSettings.None(FrameLayout.PE, end: [0x03]);
        using var gateEntered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var raw = new ManualResetEventSlim(false);
        byte[]? observed = null;
        var ordered = 0;
        var delivered = 0;
        using var pipeline = new SerialMessagePipeline(session, settings.CreateMessageDecoder(),
            _ => Interlocked.Increment(ref delivered), () => TimeSpan.FromMilliseconds(100),
            bytesAcquired: _ => Interlocked.Increment(ref ordered),
            rawBytesAcquired: bytes => { observed = bytes.ToArray(); raw.Set(); });

        var stage = Task.Factory.StartNew(() => pipeline.StageDecoder(settings.CreateMessageDecoder(), admit: () =>
        {
            gateEntered.Set();
            release.Wait();
            return false;
        }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Assert.True(gateEntered.Wait(TimeSpan.FromSeconds(2)));
            byte[] wire = [0x41, 0x03];
            transport.EnqueueReceived(wire);
            pipeline.SignalDataAvailable();
            Assert.True(raw.Wait(TimeSpan.FromSeconds(2)));
            Assert.Equal(wire, observed);
            Assert.Equal(0, Volatile.Read(ref ordered));
            Assert.True(session.QuarantineSignal.WaitOne(TimeSpan.FromSeconds(4)));
            Assert.Equal(0, Volatile.Read(ref delivered));
            Assert.Equal(0, Volatile.Read(ref ordered));
        }
        finally
        {
            release.Set();
            try
            {
                Assert.False(await stage.WaitAsync(TimeSpan.FromSeconds(2)));
                pipeline.RequestStop();
                Assert.True(pipeline.WaitForReceiveExit(TimeSpan.FromSeconds(2)));
                Assert.Equal(TransportSession.OperationResult.Quarantined,
                    session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
            }
            finally { session.FinishRetirement(); }
        }
    }

    [Fact]
    public void Invalid_fixed_silence_interval_is_rejected_during_construction()
    {
        using var owned = new AcquiredFakeSession();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SerialMessagePipeline(owned.Session, SerialProtocolSettings.None().CreateMessageDecoder(),
                _ => { }, TimeSpan.Zero));
    }

    [Fact]
    public async Task Dispose_releases_caller_while_receive_is_outstanding_and_drops_late_bytes()
    {
        var deadlines = new TransportSession.MediationTimeouts(TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        using var owned = new AcquiredFakeSession(deadlines);
        using var release = new ManualResetEventSlim(false);
        owned.Transport.ReadGate = release;
        owned.Transport.EnqueueReceived(0x11, 0x03);
        var delivered = 0;
        var acquired = 0;
        using var pipeline = new SerialMessagePipeline(
            owned.Session, SerialProtocolSettings.None(FrameLayout.PE, end: [0x03]).CreateMessageDecoder(),
            _ => Interlocked.Increment(ref delivered), TimeSpan.FromMilliseconds(100),
            bytesAcquired: _ => Interlocked.Increment(ref acquired));

        try
        {
            pipeline.SignalDataAvailable();
            Assert.True(owned.Transport.ReadEntered.Wait(TimeSpan.FromSeconds(2)));
            await Task.Run(pipeline.Dispose).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(pipeline.WaitForReceiveExit(TimeSpan.Zero));
            Assert.Equal(0, owned.Transport.CloseCalls);
            Assert.Equal(0, owned.Transport.DisposeCalls);
        }
        finally
        {
            release.Set();
            Assert.True(pipeline.WaitForReceiveExit(TimeSpan.FromSeconds(2)));
        }

        Assert.Equal(1, owned.Transport.ReadCalls);
        Assert.Equal(0, Volatile.Read(ref acquired));
        Assert.Equal(0, Volatile.Read(ref delivered));
        Assert.False(owned.Session.IsQuarantined);
    }

    [Fact]
    public void Transport_notification_flows_through_acquisition_decoding_and_dispatch()
    {
        using var owned = new AcquiredFakeSession();
        var transport = owned.Transport;
        var settings = SerialProtocolSettings.None(FrameLayout.PE, end: [0x03]);
        using var delivered = new ManualResetEventSlim();
        DecodedMessage? received = null;
        using var pipeline = new SerialMessagePipeline(
            owned.Session,
            settings.CreateMessageDecoder(),
            message => { received = message; delivered.Set(); },
            TimeSpan.FromMilliseconds(100));

        byte[] wire = [0x10, 0x20, 0x03];
        transport.EnqueueReceived(wire);
        pipeline.SignalDataAvailable();

        Assert.True(delivered.Wait(TimeSpan.FromSeconds(2)));
        Assert.NotNull(received);
        Assert.Equal(wire, received!.Frame.ToArray());
        Assert.Equal(new byte[] { 0x10, 0x20 }, received.Payload.ToArray());
        Assert.Equal(0, transport.BytesToRead);
    }

    [Fact]
    public void Silence_is_reported_to_layout_aware_decoder_after_acquisition()
    {
        using var owned = new AcquiredFakeSession();
        var transport = owned.Transport;
        var settings = SerialProtocolSettings.None(FrameLayout.P);
        using var delivered = new ManualResetEventSlim();
        DecodedMessage? received = null;
        using var pipeline = new SerialMessagePipeline(
            owned.Session,
            settings.CreateMessageDecoder(),
            message => { received = message; delivered.Set(); },
            TimeSpan.FromMilliseconds(25));

        byte[] wire = [0x41, 0x42, 0x43];
        transport.EnqueueReceived(wire);
        pipeline.SignalDataAvailable();

        Assert.True(delivered.Wait(TimeSpan.FromSeconds(2)));
        Assert.NotNull(received);
        Assert.Equal(wire, received!.Frame.ToArray());
        Assert.Equal(wire, received.Payload.ToArray());
    }

    [Fact]
    public void Aeon_PCE_settings_run_end_to_end_through_composed_pipeline()
    {
        using var owned = new AcquiredFakeSession();
        var transport = owned.Transport;
        var options = new CrcOptions
        {
            Polynomial = 0xA001,
            InitialValue = 0xFFFF,
            ExpectedResidue = 0,
            PostInvert = false,
            MsBitFirst = false,
            MsByteFirst = false
        };
        var settings = SerialProtocolSettings.Crc16(options, FrameLayout.PCE, end: [0x03]);
        var payload = new byte[] { 0x41, 0x0D, 0x0A, 0x42 };
        var wire = settings.EncodeFrame(payload);
        using var delivered = new ManualResetEventSlim();
        DecodedMessage? received = null;
        using var pipeline = new SerialMessagePipeline(
            owned.Session,
            settings.CreateMessageDecoder(),
            message => { received = message; delivered.Set(); },
            TimeSpan.FromMilliseconds(25));

        transport.EnqueueReceived(wire);
        pipeline.SignalDataAvailable();

        Assert.True(delivered.Wait(TimeSpan.FromSeconds(2)));
        Assert.NotNull(received);
        Assert.True(received!.CheckValid);
        Assert.Equal(wire, received.Frame.ToArray());
        Assert.Equal(payload, received.Payload.ToArray());
    }
}
