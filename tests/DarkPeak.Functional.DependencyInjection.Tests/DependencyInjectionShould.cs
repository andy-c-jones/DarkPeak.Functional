using System.Net;
using System.Collections.Concurrent;
using DarkPeak.Functional;
using DarkPeak.Functional.DependencyInjection;
using DarkPeak.Functional.HealthChecks;
using DarkPeak.Functional.Http;
using DarkPeak.Functional.Messaging;
using DarkPeak.Functional.Messaging.InMemory;
using DarkPeak.Functional.Redis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DarkPeak.Functional.DependencyInjection.Tests;

public class DependencyInjectionShould
{
    [Test]
    public async Task Share_named_circuit_breaker_state_with_composite_policy()
    {
        using var host = new HostBuilder()
            .UseDefaultServiceProvider(options =>
            {
                options.ValidateOnBuild = true;
                options.ValidateScopes = true;
            })
            .ConfigureServices(services =>
            {
                services.AddDarkPeakFunctional(options =>
                {
                    options.CircuitBreakers["payments"] = new()
                    {
                        FailureThreshold = 1,
                        ResetTimeout = TimeSpan.FromMinutes(1)
                    };
                    options.ResiliencePolicies["payment-client"] = new()
                    {
                        CircuitBreaker = "payments"
                    };
                });
            })
            .Build();
        await host.StartAsync();
        var breaker = host.Services.GetRequiredKeyedService<CircuitBreakerPolicy>("payments");
        var policy = host.Services.GetRequiredKeyedService<ResiliencePolicy<Error>>("payment-client");

        await policy.ExecuteAsync<int>(_ => Task.FromResult(
            Result.Failure<int, Error>(new ExternalServiceError { Message = "unavailable" })));
        var calls = 0;
        var rejected = await breaker.ExecuteAsync<int>(_ =>
        {
            calls++;
            return Task.FromResult(Result.Success<int, Error>(42));
        });

        await Assert.That(rejected is Failure<int, Error>(CircuitBreakerOpenError)).IsTrue();
        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(ReferenceEquals(
            breaker, host.Services.GetRequiredKeyedService<CircuitBreakerPolicy>("payments"))).IsTrue();
        await host.StopAsync();
    }

    [Test]
    public async Task Bind_named_policies_from_configuration_and_validate_at_startup()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DarkPeakFunctional:RetryPolicies:network:MaxAttempts"] = "4",
            ["DarkPeakFunctional:CircuitBreakers:payments:FailureThreshold"] = "2",
            ["DarkPeakFunctional:CircuitBreakers:payments:ResetTimeout"] = "00:01:00",
            ["DarkPeakFunctional:ResiliencePolicies:payment-client:CircuitBreaker"] = "payments",
            ["DarkPeakFunctional:ResiliencePolicies:payment-client:RetryPolicy"] = "network"
        }).Build();

        using var host = new HostBuilder()
            .UseDefaultServiceProvider(options =>
            {
                options.ValidateOnBuild = true;
                options.ValidateScopes = true;
            })
            .ConfigureServices(services => services.AddDarkPeakFunctional(configuration))
            .Build();
        await host.StartAsync();

        var options = host.Services.GetRequiredService<IOptions<DarkPeakFunctionalOptions>>().Value;
        var retry = host.Services.GetRequiredKeyedService<RetryPolicy>("network");
        var breaker = host.Services.GetRequiredKeyedService<CircuitBreakerPolicy>("payments");

        await Assert.That(options.RetryPolicies["network"].MaxAttempts).IsEqualTo(4);
        await Assert.That(retry).IsNotNull();
        await Assert.That(breaker.GetSnapshot().ResetTimeout).IsEqualTo(TimeSpan.FromMinutes(1));
        await host.StopAsync();
    }

    [Test]
    public async Task Fail_host_startup_when_configuration_is_invalid()
    {
        using var host = new HostBuilder()
            .ConfigureServices(services => services.AddDarkPeakFunctional(options =>
                options.CircuitBreakers["invalid"] = new() { FailureThreshold = 0 }))
            .Build();

        await Assert.That(async () => await host.StartAsync()).Throws<OptionsValidationException>();
    }

    [Test]
    public async Task Register_an_explicit_memoized_function_as_a_keyed_singleton()
    {
        var calls = 0;
        var services = new ServiceCollection();
        services.AddMemoizedFunction<int, int>("lookup", _ => key =>
        {
            calls++;
            return Task.FromResult(key * 2);
        }, options => options.WithExpiration(TimeSpan.FromMinutes(1)));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
        var memoized = provider.GetRequiredKeyedService<Func<int, Task<int>>>("lookup");

        var first = await memoized(21);
        var second = await memoized(21);

        await Assert.That(first).IsEqualTo(42);
        await Assert.That(second).IsEqualTo(42);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task Register_a_memoized_result_function_that_does_not_cache_failures()
    {
        var calls = 0;
        var services = new ServiceCollection();
        services.AddMemoizedResultFunction<int, int>("lookup", _ => _ =>
        {
            calls++;
            return Task.FromResult(calls == 1
                ? Result.Failure<int, Error>(new ExternalServiceError { Message = "try again" })
                : Result.Success<int, Error>(42));
        });
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
        var memoized = provider.GetRequiredKeyedService<Func<int, Task<Result<int, Error>>>>("lookup");

        await memoized(7);
        var result = await memoized(7);

        await Assert.That(result is Success<int, Error>(42)).IsTrue();
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task Resolve_a_cache_provider_for_an_explicit_memoized_function()
    {
        var calls = 0;
        var cache = new TestCacheProvider();
        var services = new ServiceCollection()
            .AddSingleton<ICacheProvider<int, int>>(cache);
        services.AddMemoizedFunction<int, int>(
            "lookup",
            _ => key =>
            {
                calls++;
                return Task.FromResult(key * 2);
            },
            (provider, options) => options.WithCacheProvider(
                provider.GetRequiredService<ICacheProvider<int, int>>()));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
        var memoized = provider.GetRequiredKeyedService<Func<int, Task<int>>>("lookup");

        await memoized(21);
        var result = await memoized(21);

        await Assert.That(result).IsEqualTo(42);
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(cache.Reads).IsEqualTo(2);
    }

    [Test]
    public async Task Apply_named_retry_policy_to_a_typed_http_client_without_network_access()
    {
        var attempts = 0;
        using var host = new HostBuilder()
            .UseDefaultServiceProvider(options =>
            {
                options.ValidateOnBuild = true;
                options.ValidateScopes = true;
            })
            .ConfigureServices(services =>
            {
                services.AddDarkPeakFunctional(options =>
                    options.RetryPolicies["http"] = new() { MaxAttempts = 3 });
                services.AddFunctionalHttpClient<HttpProbeClient>("probe", retryPolicyName: "http")
                    .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(() =>
                        new HttpResponseMessage(++attempts < 3 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)));
            })
            .Build();
        await host.StartAsync();

        var response = await host.Services.GetRequiredService<HttpProbeClient>().GetAsync();

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(attempts).IsEqualTo(3);
        response.Dispose();
        await host.StopAsync();
    }

    [Test]
    public async Task Preserve_request_content_when_only_a_circuit_breaker_is_configured()
    {
        var contentWasPreserved = false;
        using var host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddDarkPeakFunctional(options =>
                    options.CircuitBreakers["http"] = new());
                services.AddFunctionalHttpClient<HttpPostProbeClient>("probe", circuitBreakerName: "http")
                    .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(
                        () => new HttpResponseMessage(HttpStatusCode.OK),
                        request => contentWasPreserved = request.Content is not null));
            })
            .Build();
        await host.StartAsync();

        using var response = await host.Services.GetRequiredService<HttpPostProbeClient>().PostAsync();

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(contentWasPreserved).IsTrue();
        await host.StopAsync();
    }

    [Test]
    public async Task Report_named_circuit_breakers_in_health_checks()
    {
        using var host = new HostBuilder()
            .UseDefaultServiceProvider(options =>
            {
                options.ValidateOnBuild = true;
                options.ValidateScopes = true;
            })
            .ConfigureServices(services =>
            {
                services.AddDarkPeakFunctional(options =>
                {
                    options.CircuitBreakers["checkout"] = new() { FailureThreshold = 1 };
                    options.CircuitBreakers["healthy"] = new();
                });
                services.AddHealthChecks().AddDarkPeakFunctionalChecks();
            })
            .Build();
        await host.StartAsync();
        host.Services.GetRequiredKeyedService<CircuitBreakerPolicy>("checkout")
            .Execute(() => Result.Failure<int, Error>(new ExternalServiceError { Message = "down" }));

        var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        var entry = report.Entries["darkpeak-functional-circuit-breakers"];

        await Assert.That(entry.Status).IsEqualTo(HealthStatus.Unhealthy);
        await Assert.That(entry.Data["circuitBreaker.checkout.state"]).IsEqualTo("Open");
        await host.StopAsync();
    }

    [Test]
    public async Task Resolve_named_resilience_policy_for_messaging_consumers()
    {
        using var host = new HostBuilder()
            .UseDefaultServiceProvider(options =>
            {
                options.ValidateOnBuild = true;
                options.ValidateScopes = true;
            })
            .ConfigureServices(services =>
            {
                services.AddDarkPeakFunctional(options =>
                {
                    options.ResiliencePolicies["consumer"] = new();
                    options.ResiliencePolicies["outbox"] = new();
                });
                services.AddDarkPeakMessaging(messaging =>
                {
                    messaging.UseInMemory();
                    messaging.UseInMemoryOutbox();
                    messaging.AddConsumer<TestMessage, TestMessageHandler>(options => options with
                    {
                        Queue = "orders",
                        ResiliencePolicyName = "consumer"
                    });
                    messaging.AddOutboxDispatcher(options => options with { ResiliencePolicyName = "outbox" });
                });
            })
            .Build();

        await host.StartAsync();
        await Assert.That(host.Services.GetRequiredService<IConsumerControl>()).IsNotNull();
        await host.StopAsync();
    }

    [Test]
    public async Task Fail_redis_configuration_validation_before_host_start_completes()
    {
        using var host = new HostBuilder()
            .ConfigureServices(services => services.AddFunctionalRedisCache(_ => { }))
            .Build();

        await Assert.That(async () => await host.StartAsync()).Throws<OptionsValidationException>();
    }

    [Test]
    public async Task Bind_redis_connection_settings_without_connecting_until_the_provider_is_used()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DarkPeakFunctional:Redis:ConnectionString"] = "localhost:6379",
            ["DarkPeakFunctional:Redis:KeyPrefix"] = "catalog:",
            ["DarkPeakFunctional:Redis:DefaultTtl"] = "00:10:00"
        }).Build();
        using var host = new HostBuilder()
            .ConfigureServices(services => services.AddFunctionalRedisCache(configuration))
            .Build();

        await host.StartAsync();
        var options = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<FunctionalRedisCacheOptions>>().Value;

        await Assert.That(options.ConnectionString).IsEqualTo("localhost:6379");
        await Assert.That(options.KeyPrefix).IsEqualTo("catalog:");
        await Assert.That(options.DefaultTtl).IsEqualTo(TimeSpan.FromMinutes(10));
        await host.StopAsync();
    }

    private sealed class HttpProbeClient(HttpClient client)
    {
        public Task<HttpResponseMessage> GetAsync() => client.GetAsync("https://example.test/resource");
    }

    private sealed class HttpPostProbeClient(HttpClient client)
    {
        public Task<HttpResponseMessage> PostAsync() =>
            client.PostAsync("https://example.test/resource", new StringContent("payload"));
    }

    private sealed class StubHandler(
        Func<HttpResponseMessage> responseFactory,
        Action<HttpRequestMessage>? inspectRequest = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            inspectRequest?.Invoke(request);
            return Task.FromResult(responseFactory());
        }
    }

    private sealed class TestCacheProvider : ICacheProvider<int, int>
    {
        private readonly ConcurrentDictionary<int, int> _values = new();

        public int Reads { get; private set; }

        public Option<int> Get(int key)
        {
            Reads++;
            return _values.TryGetValue(key, out var value) ? Option.Some(value) : Option.None<int>();
        }

        public Task<Option<int>> GetAsync(int key) => Task.FromResult(Get(key));

        public void Set(int key, int value, TimeSpan? expiration) => _values[key] = value;

        public Task SetAsync(int key, int value, TimeSpan? expiration)
        {
            Set(key, value, expiration);
            return Task.CompletedTask;
        }

        public void Remove(int key) => _values.TryRemove(key, out _);

        public Task RemoveAsync(int key)
        {
            Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed record TestMessage;

    private sealed class TestMessageHandler : IMessageHandler<TestMessage>
    {
        public Task<Result<Unit, Error>> HandleAsync(
            TestMessage message,
            MessageContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success<Unit, Error>(Unit.Value));
    }
}
