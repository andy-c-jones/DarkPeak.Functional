using DarkPeak.Functional.Messaging.Contracts;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

// Adapter entry point: implement ITransportHarness over Azure Service Bus (the emulator in CI, non-gating at first), return it here and
// delete the Skip attribute. The whole transport contract then runs against Service Bus. See tests/Messaging.Contracts/README.md.
[InheritsTests]
[Skip("The Azure Service Bus transport is not implemented yet.")]
public sealed class ServiceBusTransportShould : TransportContract
{
    protected override Task<ITransportHarness> CreateHarnessAsync() => throw new NotImplementedException();
}
