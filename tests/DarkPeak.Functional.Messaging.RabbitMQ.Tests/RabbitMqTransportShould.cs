using DarkPeak.Functional.Messaging.Contracts;

namespace DarkPeak.Functional.Messaging.RabbitMQ.Tests;

// Adapter entry point: implement ITransportHarness over a RabbitMQ broker (Testcontainers.RabbitMq in CI), return it here and delete the
// Skip attribute. The whole transport contract then runs against RabbitMQ. See tests/Messaging.Contracts/README.md.
[InheritsTests]
[Skip("The RabbitMQ transport is not implemented yet.")]
public sealed class RabbitMqTransportShould : TransportContract
{
    protected override Task<ITransportHarness> CreateHarnessAsync() => throw new NotImplementedException();
}
