using Azure.Core;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

/// <summary>Registers the Azure Service Bus transport.</summary>
public static class ServiceBusMessagingBuilderExtensions
{
    /// <summary>The logger category of the transport.</summary>
    public const string LoggerCategory = "DarkPeak.Functional.Messaging.AzureServiceBus";

    /// <summary>
    /// Uses Azure Service Bus with a connection string. The transport creates the client and disposes it with the transport. It is registered once, as
    /// <see cref="ServiceBusTransport"/>, <see cref="IMessageTransport"/>, <see cref="IRequestReplyTransport"/> and <see cref="IDeadLetterTransport"/>.
    /// The queues, their dead-letter sub-queues, the session-enabled queues of ordered consumers and the reply queue must already exist: the transport
    /// never creates an entity.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="connectionString">The connection string of the namespace (or of the emulator).</param>
    /// <param name="configure">Changes the options, for example <c>options => options with { ReplyQueue = "replies" }</c>.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder UseAzureServiceBus(
        this IMessagingBuilder builder,
        string connectionString,
        Func<ServiceBusTransportOptions, ServiceBusTransportOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        return Register(builder, (_, options) => new ServiceBusClient(connectionString, options.ClientOptions), owned: true, configure);
    }

    /// <summary>
    /// Uses Azure Service Bus with a token credential, such as <c>DefaultAzureCredential</c> from Azure.Identity. The transport creates the client and
    /// disposes it with the transport. The credential needs the Send right (to send) and the Listen right (to consume, and to read dead letters) on the
    /// queues it uses.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="fullyQualifiedNamespace">The namespace host name, such as <c>contoso.servicebus.windows.net</c>.</param>
    /// <param name="credential">The credential.</param>
    /// <param name="configure">Changes the options.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder UseAzureServiceBus(
        this IMessagingBuilder builder,
        string fullyQualifiedNamespace,
        TokenCredential credential,
        Func<ServiceBusTransportOptions, ServiceBusTransportOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(fullyQualifiedNamespace);
        ArgumentNullException.ThrowIfNull(credential);

        return Register(
            builder, (_, options) => new ServiceBusClient(fullyQualifiedNamespace, credential, options.ClientOptions), owned: true, configure);
    }

    /// <summary>
    /// Uses Azure Service Bus over a client you created. You own the client: the transport does not dispose it, and
    /// <see cref="ServiceBusTransportOptions.ClientOptions"/> does not apply to it.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="client">The client.</param>
    /// <param name="configure">Changes the options.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder UseAzureServiceBus(
        this IMessagingBuilder builder,
        ServiceBusClient client,
        Func<ServiceBusTransportOptions, ServiceBusTransportOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(client);

        return Register(builder, (_, _) => client, owned: false, configure);
    }

    /// <summary>
    /// Uses Azure Service Bus over a client the factory returns the first time the transport is resolved, for a client that is registered elsewhere
    /// (the Azure SDK's client factory, for instance). The container or whoever created the client owns it: the transport does not dispose it.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="clientFactory">Returns the client.</param>
    /// <param name="configure">Changes the options.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder UseAzureServiceBus(
        this IMessagingBuilder builder,
        Func<IServiceProvider, ServiceBusClient> clientFactory,
        Func<ServiceBusTransportOptions, ServiceBusTransportOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(clientFactory);

        return Register(builder, (provider, _) => clientFactory(provider), owned: false, configure);
    }

    private static IMessagingBuilder Register(
        IMessagingBuilder builder,
        Func<IServiceProvider, ServiceBusTransportOptions, ServiceBusClient> createClient,
        bool owned,
        Func<ServiceBusTransportOptions, ServiceBusTransportOptions>? configure)
    {
        var services = builder.Services;
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(provider =>
        {
            var options = configure is null ? new ServiceBusTransportOptions() : configure(new ServiceBusTransportOptions());
            ArgumentNullException.ThrowIfNull(options);

            return new ServiceBusTransport(
                createClient(provider, options),
                options,
                provider.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory),
                provider.GetRequiredService<TimeProvider>(),
                owned);
        });

        services.AddSingleton<IMessageTransport>(provider => provider.GetRequiredService<ServiceBusTransport>());
        services.AddSingleton<IRequestReplyTransport>(provider => provider.GetRequiredService<ServiceBusTransport>());
        services.AddSingleton<IDeadLetterTransport>(provider => provider.GetRequiredService<ServiceBusTransport>());
        return builder;
    }
}
