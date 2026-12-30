namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

// The real-broker suite drains the queues it uses, so the guard in front of it is what keeps it away from a live namespace.
public sealed class EmulatorGuardShould
{
    [Test]
    [Arguments("Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;")]
    [Arguments("Endpoint=sb://127.0.0.1;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=abc=;UseDevelopmentEmulator=True")]
    [Arguments("endpoint=sb://LOCALHOST:5672/;usedevelopmentemulator=true")]
    public async Task Accept_the_development_emulator_on_this_machine(string connectionString)
    {
        await Assert.That(EmulatorGuard.Refusal(connectionString)).IsNull();
    }

    [Test]
    [Arguments("Endpoint=sb://orders.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=abc=")]
    [Arguments("Endpoint=sb://orders.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=abc=;UseDevelopmentEmulator=true")]
    [Arguments("Endpoint=sb://localhost.example.com;SharedAccessKeyName=k;SharedAccessKey=abc=;UseDevelopmentEmulator=true")]
    [Arguments("Endpoint=sb://localhost;SharedAccessKeyName=k;SharedAccessKey=abc=;UseDevelopmentEmulator=false")]
    [Arguments("Endpoint=sb://localhost;SharedAccessKeyName=k;SharedAccessKey=abc=")]
    [Arguments("Endpoint=sb://localhost;Endpoint=sb://orders.servicebus.windows.net/;UseDevelopmentEmulator=true")]
    [Arguments("Endpoint=sb://orders.servicebus.windows.net/;Endpoint=sb://localhost;UseDevelopmentEmulator=true")]
    [Arguments("Endpoint=sb://localhost;UseDevelopmentEmulator=true;UseDevelopmentEmulator=true")]
    [Arguments("Endpoint=https://localhost;UseDevelopmentEmulator=true")]
    [Arguments("UseDevelopmentEmulator=true")]
    [Arguments("not a connection string")]
    [Arguments("")]
    public async Task Refuse_anything_that_is_not_the_development_emulator_on_this_machine(string connectionString)
    {
        await Assert.That(EmulatorGuard.Refusal(connectionString)).IsNotNull();
    }

    [Test]
    public async Task Fail_the_run_without_echoing_the_connection_string()
    {
        var connectionString = "Endpoint=sb://orders.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=TOP-SECRET-KEY=";

        var failure = Assert.Throws<InvalidOperationException>(() => EmulatorGuard.ThrowUnlessEmulator(connectionString));

        await Assert.That(failure.Message).DoesNotContain("TOP-SECRET-KEY");
        await Assert.That(failure.Message).DoesNotContain("servicebus.windows.net");
        await Assert.That(failure.Message).Contains(RealServiceBusHarness.ConnectionStringVariable);
    }

    [Test]
    public async Task Refuse_a_live_namespace_before_a_client_is_created()
    {
        var connectionString = "Endpoint=sb://orders.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=abc=";

        await Assert.That(() => new RealServiceBusHarness(connectionString)).Throws<InvalidOperationException>();
    }
}
