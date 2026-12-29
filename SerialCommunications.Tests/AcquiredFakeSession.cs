using SerialCommunications.Serial;

namespace SerialCommunications.Tests;

/// <summary>Owns a healthy fake-backed session for receive component tests.</summary>
internal sealed class AcquiredFakeSession : IDisposable
{
    public FakeSerialTransport Transport { get; }
    public TransportSession Session { get; }

    public AcquiredFakeSession(TransportSession.MediationTimeouts? mediationTimeouts = null)
    {
        var factory = new FakeSerialTransportFactory();
        Transport = factory.Enqueue();
        Session = new TransportSession(factory, new SerialPortSettings("TEST"), mediationTimeouts: mediationTimeouts);
        Assert.Equal(TransportSession.OperationResult.Succeeded, Session.Acquire());
    }

    public void Dispose()
    {
        try
        {
            Assert.Equal(TransportSession.OperationResult.Succeeded,
                Session.Shutdown(TimeSpan.FromSeconds(2), _ => { }));
        }
        finally { Session.FinishRetirement(); }
    }
}
