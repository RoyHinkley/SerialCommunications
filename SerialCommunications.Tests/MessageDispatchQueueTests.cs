using SerialCommunications.Serial;
using SerialCommunications.Serial.Protocol;

namespace SerialCommunications.Tests;

public sealed class MessageDispatchQueueTests
{
    [Fact]
    public void SlowConsumerDoesNotBlockDecoding()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var secondDelivered = new ManualResetEventSlim();
        var delivered = 0;
        using var dispatch = new MessageDispatchQueue(
            Decoder(),
            _ =>
            {
                var n = Interlocked.Increment(ref delivered);
                if (n == 1)
                {
                    entered.Set();
                    release.Wait();
                }
                else secondDelivered.Set();
            });

        dispatch.Consume(new byte[] { 0x11, 0x03 });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

        try
        {
            // Exercise actual decoding independence, not the availability of a pool worker
            // while other parallel tests deliberately block threads.
            var completed = Task.Factory.StartNew(() => dispatch.Consume(new byte[] { 0x22, 0x03 }),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                .Wait(TimeSpan.FromSeconds(1));

            Assert.True(completed);
            Assert.Equal(1, Volatile.Read(ref delivered));
        }
        finally { release.Set(); }
        Assert.True(secondDelivered.Wait(TimeSpan.FromSeconds(2)));
        Assert.Equal(2, Volatile.Read(ref delivered));
    }

    [Fact]
    public void ConsumerExceptionsDoNotStopFollowingMessages()
    {
        using var delivered = new ManualResetEventSlim();
        using var errorSeen = new ManualResetEventSlim();
        var calls = 0;
        using var dispatch = new MessageDispatchQueue(
            Decoder(),
            _ =>
            {
                if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("test");
                delivered.Set();
            },
            e => { Assert.IsType<InvalidOperationException>(e); errorSeen.Set(); });

        dispatch.Consume(new byte[] { 0x11, 0x03, 0x22, 0x03 });

        Assert.True(errorSeen.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(delivered.Wait(TimeSpan.FromSeconds(2)));
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public void ErrorReporterExceptionsDoNotStopFollowingMessages()
    {
        using var delivered = new ManualResetEventSlim();
        var calls = 0;
        using var dispatch = new MessageDispatchQueue(
            Decoder(),
            _ =>
            {
                if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("consumer");
                delivered.Set();
            },
            _ => throw new InvalidOperationException("reporter"));

        dispatch.Consume(new byte[] { 0x11, 0x03, 0x22, 0x03 });

        Assert.True(delivered.Wait(TimeSpan.FromSeconds(2)));
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public void DisposeDoesNotWaitForBlockedConsumerAndDropsQueuedMessages()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var delivered = 0;
        var dispatch = new MessageDispatchQueue(
            Decoder(),
            _ =>
            {
                Interlocked.Increment(ref delivered);
                entered.Set();
                release.Wait();
            });

        dispatch.Consume(new byte[] { 0x11, 0x03 });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        dispatch.Consume(new byte[] { 0x22, 0x03 });

        var disposed = Task.Run(dispatch.Dispose).Wait(TimeSpan.FromSeconds(1));

        Assert.True(disposed);
        release.Set();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref delivered) == 1, TimeSpan.FromSeconds(1)));
        Assert.Equal(1, Volatile.Read(ref delivered));
    }

    [Fact]
    public void CallsAfterDisposeAreRejected()
    {
        var dispatch = new MessageDispatchQueue(Decoder(), _ => { });
        dispatch.Dispose();

        Assert.Throws<ObjectDisposedException>(() => dispatch.Consume(new byte[] { 0x11 }));
        Assert.Throws<ObjectDisposedException>(() => dispatch.SilenceElapsed());
        Assert.Throws<ObjectDisposedException>(() => dispatch.Reset());
    }

    [Fact]
    public async Task Decoder_lock_deadline_quarantines_session_without_admitting_settings_change()
    {
        var session = new TransportSession(new FakeSerialTransportFactory(), new SerialPortSettings("TEST"));
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = false;
        var delivered = 0;
        using var dispatch = new MessageDispatchQueue(
            Decoder(),
            _ => Interlocked.Increment(ref delivered),
            decoded: _ =>
            {
                entered.TrySetResult(true);
                release.Task.GetAwaiter().GetResult();
            },
            quarantineSignal: session.QuarantineSignal,
            quarantine: session.Quarantine);

        var consume = Task.Run(() => dispatch.Consume(new byte[] { 0x11, 0x03 }));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var stage = Task.Run(() => dispatch.StageDecoder(Decoder(), admit: () => { admitted = true; return true; }));
            await Assert.ThrowsAsync<TimeoutException>(async () => { await stage.WaitAsync(TimeSpan.FromSeconds(5)); });
            Assert.True(session.IsQuarantined);
            Assert.True(session.QuarantineSignal.WaitOne(0));
            Assert.False(admitted);
        }
        finally
        {
            release.TrySetResult(true);
            await consume.WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.Equal(0, Volatile.Read(ref delivered));
    }

    [Fact]
    public void Staged_decoder_receives_all_corrupt_pce_lookahead_in_wire_order()
    {
        var oldSettings = CorruptPceSettings();
        var oldWire = CorruptFrame(oldSettings);
        var newSettings = SerialProtocolSettings.None(FrameLayout.PE, end: [0x04]);
        var firstNewWire = newSettings.EncodeFrame([0x51]);
        var secondNewWire = newSettings.EncodeFrame([0x52]);
        var messages = new List<DecodedMessage>();
        using var dispatch = new MessageDispatchQueue(oldSettings.CreateMessageDecoder(), _ => { }, decoded: messages.Add);
        dispatch.Consume(oldWire.AsSpan(0, 2));
        var applied = false;
        Assert.True(dispatch.StageDecoder(newSettings.CreateMessageDecoder(), () => applied = true));
        Assert.False(applied);

        // Old PCE needs three bytes of lookahead. That includes a complete new
        // frame and the first byte of another one; neither belongs to the old decoder.
        dispatch.Consume([.. oldWire[2..], .. firstNewWire, .. secondNewWire]);

        Assert.True(applied);
        Assert.Equal(3, messages.Count);
        Assert.Same(oldSettings, messages[0].Settings);
        Assert.False(messages[0].CheckValid);
        Assert.Equal(oldWire, messages[0].Frame.ToArray());
        Assert.Same(newSettings, messages[1].Settings);
        Assert.Equal(firstNewWire, messages[1].Frame.ToArray());
        Assert.Same(newSettings, messages[2].Settings);
        Assert.Equal(secondNewWire, messages[2].Frame.ToArray());
        Assert.True(messages[1].CheckValid);
        Assert.True(messages[2].CheckValid);
    }

    [Fact]
    public void Silence_resolves_corrupt_pce_and_transfers_remaining_bytes_to_staged_decoder()
    {
        var oldSettings = CorruptPceSettings();
        var oldWire = CorruptFrame(oldSettings);
        var newSettings = SerialProtocolSettings.None(FrameLayout.P);
        byte[] nextWire = [0x51, 0x52];
        var messages = new List<DecodedMessage>();
        using var dispatch = new MessageDispatchQueue(oldSettings.CreateMessageDecoder(), _ => { }, decoded: messages.Add);
        dispatch.Consume(oldWire);
        Assert.Empty(messages);
        Assert.True(dispatch.StageDecoder(newSettings.CreateMessageDecoder()));
        dispatch.Consume(nextWire);
        Assert.Empty(messages);

        // Two bytes are insufficient to exhaust the old lookahead window.
        // One silence observation must resolve both candidates, without later input.
        dispatch.SilenceElapsed();

        Assert.Equal(2, messages.Count);
        Assert.Same(oldSettings, messages[0].Settings);
        Assert.False(messages[0].CheckValid);
        Assert.Equal(oldWire, messages[0].Frame.ToArray());
        Assert.Same(newSettings, messages[1].Settings);
        Assert.Equal(nextWire, messages[1].Frame.ToArray());
        Assert.True(messages[1].FramingValid);
        Assert.True(messages[1].CheckValid);
        dispatch.SilenceElapsed();
        Assert.Equal(2, messages.Count);
    }

    private static SerialProtocolSettings CorruptPceSettings() => SerialProtocolSettings.Crc16(new CrcOptions
    {
        Polynomial = 0xA001, InitialValue = 0xFFFF, ExpectedResidue = 0,
        PostInvert = false, MsBitFirst = false, MsByteFirst = false
    }, FrameLayout.PCE, end: [0x03]);

    private static byte[] CorruptFrame(SerialProtocolSettings settings)
    {
        var wire = settings.EncodeFrame([0x41, 0x42]);
        wire[^3] ^= 0x80;
        return wire;
    }

    private static IMessageDecoder Decoder() =>
        SerialProtocolSettings.None(FrameLayout.PE, end: new byte[] { 0x03 }).CreateMessageDecoder();
}
