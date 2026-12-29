using SerialCommunications.Serial;

namespace SerialCommunications.Tests;

public sealed class SerialReceiveAcquirerTests
{
    [Fact]
    public void Drain_reads_only_bytes_reported_available()
    {
        using var owned = new AcquiredFakeSession();
        var transport = owned.Transport;
        transport.EnqueueReceived(0x10, 0x20, 0x30);
        var chunks = new List<byte[]>();
        var acquirer = new SerialReceiveAcquirer(owned.Session, bytes => chunks.Add(bytes.ToArray()));

        var total = acquirer.DrainAvailable();

        Assert.Equal(3, total);
        Assert.Equal(0, transport.BytesToRead);
        Assert.Equal(1, transport.ReadCalls);
        Assert.Single(chunks);
        Assert.Equal(new byte[] { 0x10, 0x20, 0x30 }, chunks[0]);
    }

    [Fact]
    public void Drain_uses_bounded_blocks_until_transport_is_empty()
    {
        using var owned = new AcquiredFakeSession();
        var transport = owned.Transport;
        transport.EnqueueReceived(Enumerable.Range(0, 10).Select(i => (byte)i).ToArray());
        var chunks = new List<byte[]>();
        var acquirer = new SerialReceiveAcquirer(owned.Session, bytes => chunks.Add(bytes.ToArray()), bufferSize: 4);

        var total = acquirer.DrainAvailable();

        Assert.Equal(10, total);
        Assert.Equal(3, transport.ReadCalls);
        Assert.Equal(3, chunks.Count);
        Assert.Equal(new byte[] { 0, 1, 2, 3 }, chunks[0]);
        Assert.Equal(new byte[] { 4, 5, 6, 7 }, chunks[1]);
        Assert.Equal(new byte[] { 8, 9 }, chunks[2]);
    }

    [Fact]
    public void Empty_transport_does_not_issue_a_blocking_read()
    {
        using var owned = new AcquiredFakeSession();
        var transport = owned.Transport;
        var acquirer = new SerialReceiveAcquirer(owned.Session, _ => throw new InvalidOperationException());

        var total = acquirer.DrainAvailable();

        Assert.Equal(0, total);
        Assert.Equal(0, transport.ReadCalls);
    }

    [Fact]
    public void Drain_stops_at_a_block_boundary_even_when_bytes_remain()
    {
        using var owned = new AcquiredFakeSession();
        owned.Transport.EnqueueReceived(1, 2, 3, 4);
        var stop = false;
        var chunks = new List<byte[]>();
        var acquirer = new SerialReceiveAcquirer(owned.Session, bytes =>
        {
            chunks.Add(bytes.ToArray());
            stop = true;
        }, bufferSize: 2);

        Assert.Equal(2, acquirer.DrainAvailable(() => stop));
        Assert.Equal(new byte[] { 1, 2 }, Assert.Single(chunks));
        Assert.Equal(1, owned.Transport.ReadCalls);
        Assert.Equal(2, owned.Transport.BytesToRead);
    }

    [Fact]
    public void Consumer_runs_synchronously_before_reusable_buffer_is_overwritten()
    {
        using var owned = new AcquiredFakeSession();
        var transport = owned.Transport;
        transport.EnqueueReceived(1, 2, 3, 4, 5, 6);
        var chunks = new List<byte[]>();
        var acquirer = new SerialReceiveAcquirer(owned.Session, bytes => chunks.Add(bytes.ToArray()), bufferSize: 3);

        acquirer.DrainAvailable();

        Assert.Equal(new byte[] { 1, 2, 3 }, chunks[0]);
        Assert.Equal(new byte[] { 4, 5, 6 }, chunks[1]);
    }
}
