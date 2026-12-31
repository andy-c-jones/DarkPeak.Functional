using System.Collections.Frozen;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DarkPeak.Functional.Messaging;

internal sealed class MessagingBuilder(IServiceCollection services) : IMessagingBuilder
{
    internal Dictionary<Type, string> Routes { get; } = [];

    internal MessageTypeMap Types { get; } = new();

    internal HashSet<string> ConsumerNames { get; } = [];

    public IServiceCollection Services { get; } = services;
}

/// <summary>
/// Resolved only so that <c>ValidateOnBuild</c> checks everything the hosted-service factories will ask for: a missing transport or
/// serializer fails when the container is built, not when the first message arrives.
/// </summary>
internal sealed class MessagingStartupCheck(ConsumerServices consumers, IMessagePublisher publisher, IOutbox outbox, PublisherRoutes routes)
{
    internal ConsumerServices Consumers { get; } = consumers;

    internal IMessagePublisher Publisher { get; } = publisher;

    internal IOutbox Outbox { get; } = outbox;

    internal PublisherRoutes Routes { get; } = routes;
}

internal sealed class ConsumerRoutes(MessagingBuilder builder) : IConsumerRoutes
{
    internal List<IRoute> Routes { get; } = [];

    internal List<string?> Names { get; } = [];

    public IConsumerRoutes Handle<TMessage, THandler>(string? name = null) where THandler : class, IMessageHandler<TMessage>
    {
        Names.Add(builder.Types.Register(typeof(TMessage), name));
        Routes.Add(new EventRoute<TMessage>());
        MessagingServiceCollectionExtensions.AddHandler<IMessageHandler<TMessage>, THandler>(builder.Services);
        return this;
    }
}

/// <summary>Registers the messaging runtime and the consumers, publishers and outbox of an application.</summary>
public static class MessagingServiceCollectionExtensions
{
    /// <summary>
    /// Adds the messaging runtime. <paramref name="configure"/> picks the transport (<c>UseInMemory()</c>, <c>UseRabbitMq(...)</c>,
    /// <c>UseServiceBus(...)</c>, <c>UseSqs(...)</c>, <c>UseKafka(...)</c>), maps message types to queues and adds consumers. Consumers
    /// run as hosted services, so they start and stop with the host. Build the container with <c>ValidateOnBuild</c> and
    /// <c>ValidateScopes</c> in tests: a missing transport or handler then fails at once.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the transport, publishers and consumers.</param>
    /// <returns>The service collection, for chaining.</returns>
    public static IServiceCollection AddDarkPeakMessaging(this IServiceCollection services, Action<IMessagingBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new MessagingBuilder(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IMessageSerializer>(JsonMessageSerializer.Default);
        services.TryAddSingleton<MessagingLoggers>();
        services.AddSingleton<ConsumerRegistry>();
        services.AddSingleton<IConsumerControl>(sp => sp.GetRequiredService<ConsumerRegistry>());
        services.AddSingleton<ConsumerServices>();
        configure(builder);

        services.AddSingleton(builder.Types);
        services.AddSingleton(new PublisherRoutes(builder.Routes.ToFrozenDictionary()));
        services.AddSingleton<IMessagePublisher, MessagePublisher>();
        services.AddSingleton<IOutbox, OutboxStager>();
        services.AddSingleton<MessagingStartupCheck>();
        return services;
    }

    /// <summary>Sends messages of a type to a queue by default, under a stable wire name.</summary>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="destination">The queue, topic or exchange.</param>
    /// <param name="typeName">The wire name, when the type has no <see cref="MessageTypeAttribute"/>. Without either, the message carries no type.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder MapPublisher<TMessage>(this IMessagingBuilder builder, string destination, string? typeName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var messaging = Internal(builder);
        messaging.Routes[typeof(TMessage)] = destination;
        messaging.Types.Register(typeof(TMessage), typeName);
        return builder;
    }

    /// <summary>
    /// Adds a consumer of one message type. The handler is resolved from a new scope for every delivery, so it may depend on scoped services.
    /// </summary>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <typeparam name="THandler">The handler.</typeparam>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="configure">Sets the options; <see cref="ConsumerOptions.Queue"/> is required.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder AddConsumer<TMessage, THandler>(
        this IMessagingBuilder builder, Func<ConsumerOptions, ConsumerOptions> configure)
        where THandler : class, IMessageHandler<TMessage> =>
        builder.AddConsumer(configure, routes => routes.Handle<TMessage, THandler>());

    /// <summary>
    /// Adds a consumer of several message types on one queue, told apart by their stable wire names. A delivery whose type has no handler is
    /// retried up to <see cref="ConsumerOptions.MaxDeliveryAttempts"/> (the consumer may simply be deployed after the publisher), then dead-lettered.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="configure">Sets the options; <see cref="ConsumerOptions.Queue"/> is required.</param>
    /// <param name="routes">Adds a handler per message type.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder AddConsumer(
        this IMessagingBuilder builder, Func<ConsumerOptions, ConsumerOptions> configure, Action<IConsumerRoutes> routes)
    {
        var messaging = Internal(builder);
        var options = Validate(messaging, configure);
        var collected = new ConsumerRoutes(messaging);
        routes(collected);

        if (collected.Routes.Count == 0)
            throw new ArgumentException("A consumer needs at least one handler.", nameof(routes));

        // Without a name the sender cannot say which type it sent, so only a consumer with one route may go without.
        if (collected.Routes.Count > 1 && collected.Names.Any(name => name is null))
            throw new ArgumentException("Every message type on a queue with several handlers needs a wire name: add [MessageType(\"...\")].", nameof(routes));

        builder.Services.AddSingleton<IHostedService>(
            sp => new DispatchingConsumerHost(
                sp.GetRequiredService<ConsumerServices>(), ResolveResilience(sp, options), collected.Routes));
        return builder;
    }

    /// <summary>
    /// Adds a consumer whose handler gets up to <see cref="ConsumerOptions.MaxBatchSize"/> messages at once and answers for each of them. With
    /// <see cref="ConsumerOptions.Ordered"/> a batch holds messages of one ordering key only and the results are read as a sequence: the
    /// failure that comes first is retried in place, alone, and the items after it are handled again in order.
    /// </summary>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <typeparam name="THandler">The batch handler.</typeparam>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="configure">Sets the options; <see cref="ConsumerOptions.Queue"/> is required and <see cref="ConsumerOptions.MaxBatchSize"/> must be at least 2.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder AddBatchConsumer<TMessage, THandler>(
        this IMessagingBuilder builder, Func<ConsumerOptions, ConsumerOptions> configure)
        where THandler : class, IBatchMessageHandler<TMessage>
    {
        var messaging = Internal(builder);
        var options = Validate(messaging, configure);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxBatchSize, 2, nameof(ConsumerOptions.MaxBatchSize));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.MaxBatchWait, TimeSpan.Zero, nameof(ConsumerOptions.MaxBatchWait));

        messaging.Types.Register(typeof(TMessage), null);
        AddHandler<IBatchMessageHandler<TMessage>, THandler>(builder.Services);
        builder.Services.AddSingleton<IHostedService>(
            sp => new BatchConsumerHost<TMessage>(
                sp.GetRequiredService<ConsumerServices>(), ResolveResilience(sp, options)));
        return builder;
    }

    /// <summary>
    /// Adds a consumer that handles requests and sends the answer, or the failure, to the reply address of each. A failure that is a final
    /// answer (not found, validation, conflict ...) is the reply; a transient one is retried while the caller waits. The reply is sent
    /// before the request is acknowledged, so a request handler can run twice and should be idempotent.
    /// </summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResponse">The response type.</typeparam>
    /// <typeparam name="THandler">The request handler.</typeparam>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="configure">Sets the options; <see cref="ConsumerOptions.Queue"/> is required.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder AddRequestHandler<TRequest, TResponse, THandler>(
        this IMessagingBuilder builder, Func<ConsumerOptions, ConsumerOptions> configure)
        where THandler : class, IRequestHandler<TRequest, TResponse>
    {
        var messaging = Internal(builder);
        var options = Validate(messaging, configure);
        if (options.Ordered)
            throw new ArgumentException("A request consumer cannot be ordered: callers are waiting.", nameof(configure));

        messaging.Types.Register(typeof(TRequest), null);
        AddHandler<IRequestHandler<TRequest, TResponse>, THandler>(builder.Services);
        builder.Services.AddSingleton<IHostedService>(
            sp => new RequestConsumerHost<TRequest, TResponse>(
                sp.GetRequiredService<ConsumerServices>(), ResolveResilience(sp, options)));
        return builder;
    }

    /// <summary>
    /// Adds <see cref="IMessageRequester"/>. It needs a transport that implements <see cref="IRequestReplyTransport"/>, which all of them do, and
    /// opens one reply channel on its first request.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder AddRequester(this IMessagingBuilder builder)
    {
        builder.Services.AddSingleton<IMessageRequester, MessageRequester>();
        return builder;
    }

    /// <summary>Adds <see cref="IDeadLetterReplayer"/>, which needs a transport that implements <see cref="IDeadLetterTransport"/>.</summary>
    /// <param name="builder">The messaging builder.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder AddDeadLetterReplay(this IMessagingBuilder builder)
    {
        builder.Services.AddSingleton<IDeadLetterReplayer, DeadLetterReplayer>();
        return builder;
    }

    /// <summary>
    /// Adds the hosted service that sends the entries staged in the outbox. It needs an <see cref="IOutboxStore"/> from a store package
    /// (<c>UseDapperOutbox</c>, <c>UseEntityFrameworkOutbox</c>) or <c>UseInMemoryOutbox()</c>.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="configure">Sets the options.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder AddOutboxDispatcher(this IMessagingBuilder builder, Func<OutboxOptions, OutboxOptions>? configure = null)
    {
        var options = configure?.Invoke(new OutboxOptions()) ?? new OutboxOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BatchSize, 1, nameof(OutboxOptions.BatchSize));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxAttempts, 1, nameof(OutboxOptions.MaxAttempts));

        if (options.Resilience is not null && options.ResiliencePolicyName is not null)
            throw new ArgumentException("Set either Resilience or ResiliencePolicyName, not both.", nameof(configure));

        builder.Services.AddSingleton(sp => new OutboxRegistration(ResolveResilience(sp, options)));
        builder.Services.AddSingleton<IHostedService, OutboxDispatcher>();
        return builder;
    }

    internal static void AddHandler<TService, THandler>(IServiceCollection services)
        where TService : class
        where THandler : class, TService
    {
        // Two consumers of one message type may share a handler; a different one would silently replace it.
        if (services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(TService)) is { } existing
            && existing.ImplementationType != typeof(THandler))
            throw new InvalidOperationException(
                $"{typeof(TService).Name} is already handled by {existing.ImplementationType?.Name}; a message type has one handler.");

        services.TryAddScoped<TService, THandler>();
    }

    private static MessagingBuilder Internal(IMessagingBuilder builder) =>
        builder as MessagingBuilder
        ?? throw new ArgumentException("Use the builder passed to AddDarkPeakMessaging.", nameof(builder));

    private static ConsumerOptions Validate(MessagingBuilder builder, Func<ConsumerOptions, ConsumerOptions> configure)
    {
        var options = configure(new ConsumerOptions());
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Queue, nameof(ConsumerOptions.Queue));
        if (options.Resilience is not null && options.ResiliencePolicyName is not null)
            throw new ArgumentException("Set either Resilience or ResiliencePolicyName, not both.", nameof(configure));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxConcurrency, 1, nameof(ConsumerOptions.MaxConcurrency));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxDeliveryAttempts, 1, nameof(ConsumerOptions.MaxDeliveryAttempts));
        if (!builder.ConsumerNames.Add(options.ConsumerName))
            throw new ArgumentException($"A consumer named '{options.ConsumerName}' is already registered; give each consumer of a queue a unique Name.", nameof(configure));

        return options;
    }

    private static ConsumerOptions ResolveResilience(IServiceProvider services, ConsumerOptions options) =>
        options.ResiliencePolicyName is { } name
            ? options with { Resilience = services.GetRequiredKeyedService<ResiliencePolicy<Error>>(name) }
            : options;

    private static OutboxOptions ResolveResilience(IServiceProvider services, OutboxOptions options) =>
        options.ResiliencePolicyName is { } name
            ? options with { Resilience = services.GetRequiredKeyedService<ResiliencePolicy<Error>>(name) }
            : options;
}
