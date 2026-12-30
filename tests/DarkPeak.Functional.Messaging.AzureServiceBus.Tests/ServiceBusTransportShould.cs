using DarkPeak.Functional.Messaging.Contracts;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

// The transport contract against the Service Bus emulator, with the queues the transport never creates: the entities in emulator/Config.json
// (copied to the test output). Set DARKPEAK_SERVICEBUS_CONNECTION_STRING to run it; without it every test is skipped with a reason, and CI's
// servicebus-emulator job fails when any of them is. The suite drains the queues it uses, so EmulatorGuard refuses any connection string that is
// not the development emulator on this machine (the run fails, it is not skipped): never point it at a real namespace.
// FakeServiceBusTransportShould runs the same contract with no broker, on every build.
//
// Emulator:  Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;
//            (start the emulator with emulator/Config.json as its configuration)
[InheritsTests]
[NotInParallel("servicebus")]
public sealed class ServiceBusTransportShould : TransportContract
{
    protected override Task<ITransportHarness> CreateHarnessAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable(RealServiceBusHarness.ConnectionStringVariable);
        Skip.When(
            string.IsNullOrWhiteSpace(connectionString),
            $"Set {RealServiceBusHarness.ConnectionStringVariable} to the Service Bus emulator's connection string to run the transport contract.");

        return Task.FromResult<ITransportHarness>(new RealServiceBusHarness(connectionString!));
    }
}
