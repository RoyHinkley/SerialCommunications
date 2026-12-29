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

        var completed = Task.Run(() => dispatch.Consume(new byte[] { 0x22, 0x03 }))
            .Wait(TimeSpan.FromSeconds(1));

        Assert.True(completed);
        Assert.Equal(1, Volatile.Read(ref delivered));
        release.Set();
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

    private static IMessageDecoder Decoder() =>
        SerialProtocolSettings.None(FrameLayout.PE, end: new byte[] { 0x03 }).CreateMessageDecoder();
}
