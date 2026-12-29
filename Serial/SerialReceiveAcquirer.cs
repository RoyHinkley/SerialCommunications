namespace SerialCommunications.Serial;

/// <summary>Drains bytes already reported available by a serial transport and forwards them in blocks.</summary>
/// <remarks>
/// This class performs acquisition only. It assigns no message boundaries and performs no decoding, integrity
/// validation, logging, or application dispatch. The supplied consumer is invoked synchronously before the
/// reusable acquisition buffer may be overwritten.
/// </remarks>
internal sealed class SerialReceiveAcquirer
{
    private readonly TransportSession session;
    private readonly Action<ReadOnlyMemory<byte>> bytesAcquired;
    private readonly byte[] buffer;

    public SerialReceiveAcquirer(
        TransportSession session,
        Action<ReadOnlyMemory<byte>> bytesAcquired,
        int bufferSize = 4096)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        this.bytesAcquired = bytesAcquired ?? throw new ArgumentNullException(nameof(bytesAcquired));
        if (bufferSize <= 0) throw new ArgumentOutOfRangeException(nameof(bufferSize));
        buffer = new byte[bufferSize];
    }

    /// <summary>Drains currently available bytes in bounded blocks until empty, stopped, or quarantined.</summary>
    /// <remarks>The owner may request stop independently of session retirement. An already admitted read may return
    /// afterward; its bytes are not forwarded when stop is observed.</remarks>
    public int DrainAvailable(Func<bool>? stopRequested = null)
    {
        bool Stopping() => session.IsQuarantined || stopRequested?.Invoke() == true;

        var total = 0;
        while (!Stopping())
        {
            var status = session.GetBytesToRead(out var available);
            if (Stopping() || status == TransportSession.OperationResult.Rejected) break;
            if (status != TransportSession.OperationResult.Succeeded)
                throw new IOException($"Receive availability query {status}: {session.LastFailure?.Message}");
            if (available <= 0) break;

            var requested = Math.Min(available, buffer.Length);
            status = session.ReadBytes(buffer, 0, requested, out var bytesRead);
            if (Stopping() || status == TransportSession.OperationResult.Rejected) break;
            if (status != TransportSession.OperationResult.Succeeded)
                throw new IOException($"Receive operation {status}: {session.LastFailure?.Message}");
            if (bytesRead <= 0) break;

            total += bytesRead;
            bytesAcquired(buffer.AsMemory(0, bytesRead));
        }
        return total;
    }
}
