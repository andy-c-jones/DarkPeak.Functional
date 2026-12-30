using DarkPeak.Functional.Messaging.Contracts;

namespace DarkPeak.Functional.Messaging.Kafka.Tests;

// Adapter entry point: implement ITransportHarness over Kafka (Testcontainers.Kafka in CI), return it here and delete the Skip attribute.
// The whole transport contract then runs against Kafka. See tests/Messaging.Contracts/README.md.
[InheritsTests]
[Skip("The Kafka transport is not implemented yet.")]
public sealed class KafkaTransportShould : TransportContract
{
    protected override Task<ITransportHarness> CreateHarnessAsync() => throw new NotImplementedException();
}
