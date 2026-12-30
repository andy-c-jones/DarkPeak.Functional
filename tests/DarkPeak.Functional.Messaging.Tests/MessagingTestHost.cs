using System.Collections.Concurrent;
using DarkPeak.Functional.Messaging.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.Tests;

/// <summary>A log entry the runtime wrote: the event id, the level and the rendered message.</summary>
public sealed record LogEntry(int EventId, LogLevel Level, string Message);

/// <summary>Collects what the runtime logs, so a test can assert event ids and that nothing sensitive is written.</summary>
public sealed class CapturingLoggerFactory : ILoggerFactory
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();

    public IReadOnlyList<LogEntry> Entries => [.. _entries];

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(_entries);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(ConcurrentQueue<LogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Enqueue(new LogEntry(eventId.Id, logLevel, formatter(state, exception)));
    }
}

/// <summary>
/// Builds a real service provider with <c>ValidateOnBuild</c> and <c>ValidateScopes</c>, starts every hosted service the way the host does and
/// stops them again, so the tests exercise the registration and the lifetimes, not only the classes.
/// </summary>
public sealed class MessagingTestHost : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly List<IHostedService> _started = [];

    private MessagingTestHost(ServiceProvider provider, CapturingLoggerFactory logs)
    {
        _provider = provider;
        Logs = logs;
    }

    public CapturingLoggerFactory Logs { get; }

    public IServiceProvider Services => _provider;

    public InMemoryTransport Transport => _provider.GetRequiredService<InMemoryTransport>();

    public IMessagePublisher Publisher => _provider.GetRequiredService<IMessagePublisher>();

    public IConsumerControl Control => _provider.GetRequiredService<IConsumerControl>();

    public static async Task<MessagingTestHost> StartAsync(
        Action<IMessagingBuilder> configure, Action<IServiceCollection>? services = null, bool useInMemory = true)
    {
        var logs = new CapturingLoggerFactory();
        var collection = new ServiceCollection();
        collection.AddSingleton<ILoggerFactory>(logs);
        services?.Invoke(collection);
        collection.AddDarkPeakMessaging(builder =>
        {
            if (useInMemory)
                builder.UseInMemory();

            configure(builder);
        });

        var provider = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var host = new MessagingTestHost(provider, logs);
        foreach (var hosted in provider.GetServices<IHostedService>())
        {
            await hosted.StartAsync(CancellationToken.None);
            host._started.Add(hosted);
        }

        await host.WaitForConsumersAsync();
        return host;
    }

    /// <summary>Waits until every registered consumer is running on the transport.</summary>
    public async Task WaitForConsumersAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var name in Control.Consumers)
        {
            while (Control.Status(name) is not Success<ConsumerStatus, Error>(var status) || status.State != ConsumerState.Running)
            {
                await Task.Delay(10, timeout.Token);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var hosted in _started)
            await hosted.StopAsync(CancellationToken.None);

        await _provider.DisposeAsync();
    }
}

/// <summary>Records what the test handlers saw. Registered as a singleton; the scoped handlers take it by constructor.</summary>
public sealed class Recorder
{
    private readonly ConcurrentQueue<string> _events = new();
    private readonly SemaphoreSlim _signal = new(0);

    public IReadOnlyList<string> Events => [.. _events];

    public void Add(string text)
    {
        _events.Enqueue(text);
        _signal.Release();
    }

    /// <summary>Waits until at least <paramref name="count"/> events were recorded.</summary>
    public async Task<IReadOnlyList<string>> WaitForAsync(int count, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        while (_events.Count < count)
        {
            try
            {
                await _signal.WaitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Expected {count} events, saw {_events.Count}: {string.Join(", ", _events)}");
            }
        }

        return Events;
    }

    /// <summary>Waits a short time and returns the events, for asserting that nothing more happened.</summary>
    public async Task<IReadOnlyList<string>> SettleAsync(TimeSpan? quiet = null)
    {
        await Task.Delay(quiet ?? TimeSpan.FromMilliseconds(300));
        return Events;
    }
}

public sealed record OrderPlaced(string Id, int Amount = 0);

public sealed record OrderCancelled(string Id);

[MessageType("order.shipped", Aliases = ["shipment.sent"])]
public sealed record OrderShipped(string Id);

[MessageType("order.paid")]
public sealed record OrderPaid(string Id);

[MessageType("price.query")]
public sealed record PriceQuery(string Sku);

public sealed record Price(string Sku, decimal Amount);
