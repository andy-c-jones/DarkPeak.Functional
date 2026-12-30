using DarkPeak.Functional.Messaging.Contracts;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

// The transport contract against a real Service Bus namespace or the Service Bus emulator, with the queues the transport never creates: the
// entities in emulator/Config.json (copied to the test output). Set DARKPEAK_SERVICEBUS_CONNECTION_STRING to run it; without it every test
// is skipped with a reason. FakeServiceBusTransportShould runs the same contract with no broker, on every build.
//
// Emulator:  Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;
//            (start the emulator with emulator/Config.json as its configuration; a real namespace needs the same queues, see RealServiceBusHarness)
[InheritsTests]
[NotInParallel("servicebus")]
public sealed class ServiceBusTransportShould : TransportContract
{
    protected override Task<ITransportHarness> CreateHarnessAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable(RealServiceBusHarness.ConnectionStringVariable);
        Skip.When(
            string.IsNullOrWhiteSpace(connectionString),
            $"Set {RealServiceBusHarness.ConnectionStringVariable} to run the transport contract against Azure Service Bus or the emulator.");

        return Task.FromResult<ITransportHarness>(new RealServiceBusHarness(connectionString!));
    }
}
