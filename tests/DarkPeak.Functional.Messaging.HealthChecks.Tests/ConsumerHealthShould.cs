using DarkPeak.Functional.Messaging.HealthChecks;
using DarkPeak.Functional.Messaging.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace DarkPeak.Functional.Messaging.HealthChecks.Tests;

public sealed record Ping(string Id);

public sealed class PingHandler : IMessageHandler<Ping>
{
    public Task<Result<Unit, Error>> HandleAsync(Ping message, MessageContext context, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success<Unit, Error>(Unit.Value));
}

public sealed class ConsumerHealthShould
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly ConsumerHealthOptions Defaults = new();

    private static ConsumerStatus Status(
        ConsumerState state, TimeSpan? inStateFor = null, bool manual = false, TimeSpan? circuitFor = null, Error? lastError = null) =>
        new("orders", state, Now - (inStateFor ?? TimeSpan.Zero), manual, circuitFor is { } span ? Now + span : null, lastError);

    [Test]
    public async Task Report_a_running_consumer_as_healthy()
    {
        var result = ConsumerHealth.Map(Status(ConsumerState.Running), Defaults, Now, HealthStatus.Unhealthy);

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(result.Data["queue"]).IsEqualTo("orders");
        await Assert.That(result.Data["state"]).IsEqualTo("Running");
    }

    [Test]
    public async Task Report_a_consumer_paused_by_an_open_circuit_as_degraded()
    {
        var result = ConsumerHealth.Map(Status(ConsumerState.Paused, circuitFor: TimeSpan.FromSeconds(20)), Defaults, Now, HealthStatus.Unhealthy);

        await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(result.Data.ContainsKey("pausedByCircuitUntil")).IsTrue();
    }

    [Test]
    public async Task Report_a_consumer_an_operator_paused_as_healthy_unless_told_otherwise()
    {
        var paused = Status(ConsumerState.Paused, manual: true);

        await Assert.That(ConsumerHealth.Map(paused, Defaults, Now, HealthStatus.Unhealthy).Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(ConsumerHealth.Map(paused, new ConsumerHealthOptions { ManualPauseIsDegraded = true }, Now, HealthStatus.Unhealthy).Status)
            .IsEqualTo(HealthStatus.Degraded);
    }

    [Test]
    public async Task Report_a_reconnecting_consumer_as_degraded_until_the_tolerance_has_passed()
    {
        var brief = Status(ConsumerState.Recovering, TimeSpan.FromSeconds(30));
        var long_ = Status(ConsumerState.Recovering, TimeSpan.FromMinutes(5));

        await Assert.That(ConsumerHealth.Map(brief, Defaults, Now, HealthStatus.Unhealthy).Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(ConsumerHealth.Map(long_, Defaults, Now, HealthStatus.Unhealthy).Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(ConsumerHealth.Map(long_, new ConsumerHealthOptions { RecoveringTolerance = TimeSpan.FromMinutes(10) }, Now, HealthStatus.Unhealthy).Status)
            .IsEqualTo(HealthStatus.Degraded);
    }

    [Test]
    [Arguments(ConsumerState.Faulted)]
    [Arguments(ConsumerState.Stopped)]
    public async Task Report_a_faulted_or_stopped_consumer_with_the_configured_failure_status(ConsumerState state)
    {
        var status = Status(state);

        await Assert.That(ConsumerHealth.Map(status, Defaults, Now, HealthStatus.Unhealthy).Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(ConsumerHealth.Map(status, Defaults, Now, HealthStatus.Degraded).Status).IsEqualTo(HealthStatus.Degraded);
    }

    [Test]
    public async Task Name_the_type_of_the_last_error_but_never_its_message()
    {
        var status = Status(ConsumerState.Faulted, lastError: new ExternalServiceError { Message = "amqp://user:hunter2@broker/" });

        var result = ConsumerHealth.Map(status, Defaults, Now, HealthStatus.Unhealthy);

        await Assert.That(result.Data["lastErrorType"]).IsEqualTo("ExternalServiceError");
        await Assert.That(result.Description ?? "").DoesNotContain("hunter2");
        await Assert.That(result.Exception).IsNull();
        await Assert.That(result.Data.Values.Any(value => value.ToString()!.Contains("hunter2"))).IsFalse();
    }

    private static ServiceProvider Build(Action<IHealthChecksBuilder> checks, params string[] queues)
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(Microsoft.Extensions.Logging.Abstractions.NullLogger<>));
        checks(services.AddHealthChecks());
        services.AddDarkPeakMessaging(builder =>
        {
            builder.UseInMemory();
            foreach (var queue in queues)
                builder.AddConsumer<Ping, PingHandler>(o => o with { Queue = queue });
        });
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private static async Task<List<IHostedService>> StartAsync(ServiceProvider provider)
    {
        var started = provider.GetServices<IHostedService>().ToList();
        foreach (var hosted in started)
            await hosted.StartAsync(CancellationToken.None);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var control = provider.GetRequiredService<IConsumerControl>();
        foreach (var name in control.Consumers)
        {
            while (control.Status(name) is not Success<ConsumerStatus, Error>({ State: ConsumerState.Running }))
                await Task.Delay(10, timeout.Token);
        }

        return started;
    }

    [Test]
    public async Task Run_through_the_health_check_service_with_the_real_runtime()
    {
        await using var provider = Build(
            checks => checks
                .AddMessagingHealthCheck(tags: ["ready"])
                .AddConsumerHealthCheck("orders", tags: ["ready"])
                .AddConsumerHealthCheck("missing"),
            "orders",
            "invoices");
        var started = await StartAsync(provider);
        var health = provider.GetRequiredService<HealthCheckService>();
        var control = provider.GetRequiredService<IConsumerControl>();

        var running = await health.CheckHealthAsync();
        await control.PauseAsync("orders");
        var operatorPause = await health.CheckHealthAsync(registration => registration.Tags.Contains("ready"));
        foreach (var hosted in started)
            await hosted.StopAsync(CancellationToken.None);
        var stopped = await health.CheckHealthAsync(registration => registration.Name == "messaging.orders");

        await Assert.That(running.Entries["messaging"].Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(running.Entries["messaging.orders"].Status).IsEqualTo(HealthStatus.Healthy);

        // A consumer nobody registered is a failing check, not an exception.
        await Assert.That(running.Entries["messaging.missing"].Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(operatorPause.Entries.Keys).IsEquivalentTo(["messaging", "messaging.orders"]);
        await Assert.That(operatorPause.Entries["messaging.orders"].Status).IsEqualTo(HealthStatus.Healthy);
        await Assert.That(stopped.Entries["messaging.orders"].Status).IsEqualTo(HealthStatus.Unhealthy);
    }

    [Test]
    public async Task Report_the_worst_consumer_for_the_aggregate_check()
    {
        await using var provider = Build(
            checks => checks.AddMessagingHealthCheck(configure: o => o with { ManualPauseIsDegraded = true }),
            "orders",
            "invoices");
        await StartAsync(provider);
        await provider.GetRequiredService<IConsumerControl>().PauseAsync("invoices");

        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        var entry = report.Entries["messaging"];

        await Assert.That(entry.Status).IsEqualTo(HealthStatus.Degraded);
        await Assert.That(entry.Data["orders"]).IsEqualTo("Healthy: Running");
        await Assert.That(entry.Data["invoices"]).IsEqualTo("Degraded: Paused");
    }

    [Test]
    public async Task Be_healthy_when_there_is_nothing_to_consume()
    {
        await using var provider = Build(checks => checks.AddMessagingHealthCheck());

        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        await Assert.That(report.Entries["messaging"].Status).IsEqualTo(HealthStatus.Healthy);
    }
}
