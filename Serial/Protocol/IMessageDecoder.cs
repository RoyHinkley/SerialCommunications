namespace SerialCommunications.Serial.Protocol;

/// <summary>Incrementally converts received byte chunks into framed, checked messages.</summary>
internal interface IMessageDecoder
{
    /// <summary>Whether the framing strategy currently holds bytes from an incomplete message.</summary>
    bool HasPendingData { get; }

    /// <summary>Consumes another transport-delivered chunk without assigning protocol meaning to the chunk boundary.</summary>
    /// <remarks>Before reporting a message, remove its bytes from pending state. A staged transition may then take
    /// any already-consumed lookahead belonging to subsequent messages, but only when consuming one byte at a time.</remarks>
    void Consume(ReadOnlySpan<byte> bytes, Action<DecodedMessage> messageReady);

    /// <summary>Reports an explicit receive-silence event to framing strategies for which silence is meaningful.</summary>
    void SilenceElapsed(Action<DecodedMessage> messageReady);

    /// <summary>Returns and clears unassigned buffered bytes for transfer to a replacement decoder at a message boundary.</summary>
    byte[] TakePendingBytes();

    /// <summary>Discards incomplete receive state.</summary>
    void Reset();
}
