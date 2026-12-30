using System.Collections.Concurrent;
using SerialCommunications.Serial;

namespace SerialCommunications.Tests;

public sealed class DiagnosticCompletenessTests
{
    [Fact]
    public void Acquisition_and_shutdown_record_the_actual_stages_and_original_endpoint()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        var settings = new SerialPortSettings("TEST", 9600);
        using var channel = new SerialChannel(settings, factory);
        var records = new ConcurrentQueue<TraceRecord>();
        channel.Trace += records.Enqueue;
        channel.Error += records.Enqueue;
        Assert.True(channel.Connect());
        channel.PortSettings = new SerialPortSettings("FUTURE");
        Assert.False(channel.Connect());
        Assert.True(channel.Disconnect());
        Assert.True(SpinWait.SpinUntil(() => records.Any(r => r.Observation is TransportOperationTrace
        { Operation: "dispose", Stage: TransportOperationStage.Returned }), TimeSpan.FromSeconds(2)));
        Assert.Equal(settings, Assert.IsType<PortSettingsTrace>(Assert.Single(records.Where(r => r.Observation is PortSettingsTrace)).Observation).Settings);
        string[] operations = ["create", "subscribe_data", "subscribe_pin", "subscribe_error", "open", "discard_out", "discard_in",
            "outstanding operations", "unsubscribe_data", "unsubscribe_pin", "unsubscribe_error", "close", "dispose"];
        Assert.Equal(operations.SelectMany(name => new[] { (name, TransportOperationStage.Starting), (name, TransportOperationStage.Returned) }),
            records.Where(r => r.Observation is TransportOperationTrace).Select(r =>
            {
                Assert.Equal("TEST", r.EndpointName);
                var observation = (TransportOperationTrace)r.Observation;
                return (observation.Operation, observation.Stage);
            }));
        Assert.Equal(1, transport.DisposeCalls);
        Assert.Equal("TEST", Assert.Single(records.Where(r => r.IsError)).EndpointName);
        Assert.Contains(records, r => r.Observation is ProtocolSettingsTrace { Stage: ProtocolSettingsStage.Applied });
    }

    [Fact]
    public void Modem_query_failure_and_OS_error_are_visible_without_retiring_the_channel()
    {
        var factory = new FakeSerialTransportFactory();
        var transport = factory.Enqueue();
        var failure = new IOException("injected CTS failure");
        using var channel = new SerialChannel(new SerialPortSettings("TEST"), factory);
        var errors = new ConcurrentQueue<TraceRecord>();
        channel.Error += errors.Enqueue;
        transport.BeforeMediationOperation = name =>
        {
            if (name == "CTS state") throw failure;
        };
        Assert.True(channel.Connect());
        channel.PortSettings = new SerialPortSettings("FUTURE");
        transport.RaiseErrorReceived(SerialLineError.ReceiveParity | SerialLineError.Frame);
        Assert.True(SpinWait.SpinUntil(() => errors.Any(r => r.Observation is SerialLineErrorTrace), TimeSpan.FromSeconds(2)));
        var signals = Assert.Single(errors.Where(r => r.Category == TraceCategory.Signals));
        Assert.Same(failure, Assert.IsType<TraceText>(signals.Observation).Failure);
        var line = Assert.Single(errors.Where(r => r.Observation is SerialLineErrorTrace));
        Assert.Equal(SerialLineError.ReceiveParity | SerialLineError.Frame, Assert.IsType<SerialLineErrorTrace>(line.Observation).Errors);
        Assert.All(errors, record => { Assert.True(record.IsError); Assert.Equal("TEST", record.EndpointName); });
        Assert.True(channel.Ready);
        Assert.True(channel.ConnectionRequested);
        Assert.True(channel.Disconnect());
    }

    [Fact]
    public async Task Repeated_recovery_failures_remain_available_as_noisy_observations()
    {
        var factory = new FakeSerialTransportFactory();
        factory.Enqueue().OpenException = new IOException("initial failure");
        for (var i = 0; i < 5; i++)
            factory.Enqueue().OpenException = new IOException("identical recovery failure");
        factory.Enqueue();
        using var channel = new SerialChannel(new SerialPortSettings("TEST"), factory)
        {
            RecoveryPolicy = new SerialRecoveryPolicy(TimeSpan.FromMilliseconds(20))
        };
        var errors = new ConcurrentQueue<TraceRecord>();
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.Error += errors.Enqueue;
        channel.Trace += record =>
        {
            if (record.Observation is RecoveryTrace { Stage: TraceRecoveryStage.Recovered }) recovered.TrySetResult();
        };
        Assert.False(channel.Connect());
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var failures = errors.Where(r => r.Observation is RecoveryTrace { Stage: TraceRecoveryStage.Failed }).ToArray();
        Assert.Equal(5, failures.Length);
        Assert.All(failures[..3], r => Assert.Equal(TraceFlags.None, r.Flags));
        Assert.All(failures[3..], r => Assert.Equal(TraceFlags.Noisy, r.Flags));
        Assert.True(channel.Ready);
    }
}
