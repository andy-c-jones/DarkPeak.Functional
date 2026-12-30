using DarkPeak.Functional.Messaging.Contracts;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

// Adapter entry point: implement ITransportHarness over SQS (ElasticMQ in CI), return it here and delete the Skip attribute. The whole
// transport contract then runs against SQS. See tests/Messaging.Contracts/README.md.
[InheritsTests]
[Skip("The Amazon SQS transport is not implemented yet.")]
public sealed class SqsTransportShould : TransportContract
{
    protected override Task<ITransportHarness> CreateHarnessAsync() => throw new NotImplementedException();
}
