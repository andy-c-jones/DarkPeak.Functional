using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.Kafka;

/// <summary>Settings shared by the Kafka transport's producer, consumers and admin client.</summary>
public sealed record KafkaTransportOptions
{
    /// <summary>Gets the connection settings, including bootstrap servers and any TLS or SASL settings.</summary>
    public required ClientConfig Client { get; init; }

    /// <summary>
    /// Gets whether to create missing <c>.retry.0</c> (immediate), <c>.retry.1</c> (up to 30 seconds),
    /// <c>.retry.2</c> (longer) and <c>.dead-letter</c> topics with the source's partition count and replication,
    /// and the shared reply topic on first use. The application must always provision its own source topics.
    /// </summary>
    public bool DeclareTopology { get; init; } = true;

    /// <summary>Gets the prefix to prepend to consumer names and replay and reply group ids.</summary>
    public string GroupIdPrefix { get; init; } = "";

    /// <summary>
    /// Gets the shared topic on which each requester listens for its own instance key.
    /// A newly declared reply topic has a five-minute retention period.
    /// </summary>
    public string ReplyTopic { get; init; } = "darkpeak.replies";

    /// <summary>Gets the time to wait for cancelled handlers on a partition revocation.</summary>
    public TimeSpan RebalanceGracePeriod { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets the timeout for broker metadata, consumer start, replay reads and publish confirmation.</summary>
    public TimeSpan BrokerTimeout { get; init; } = TimeSpan.FromSeconds(30);

    internal KafkaTransportOptions Snapshot()
    {
        ArgumentNullException.ThrowIfNull(Client);
        ArgumentException.ThrowIfNullOrWhiteSpace(Client.BootstrapServers);
        ArgumentOutOfRangeException.ThrowIfLessThan(BrokerTimeout, TimeSpan.FromMilliseconds(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(BrokerTimeout, TimeSpan.FromMilliseconds(int.MaxValue));
        ArgumentOutOfRangeException.ThrowIfLessThan(RebalanceGracePeriod, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(RebalanceGracePeriod, TimeSpan.FromMilliseconds(int.MaxValue));
        return this with { Client = new ClientConfig(Client.ToDictionary()) };
    }
}

/// <summary>Registers the Kafka transport and its capabilities.</summary>
public static class KafkaMessagingBuilderExtensions
{
    /// <summary>Uses Kafka with the given bootstrap servers and default transport settings.</summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="bootstrapServers">The comma-separated list of broker addresses.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder UseKafka(this IMessagingBuilder builder, string bootstrapServers) =>
        builder.UseKafka(new KafkaTransportOptions { Client = new ClientConfig { BootstrapServers = bootstrapServers } });

    /// <summary>Uses one Kafka transport for messaging, request/reply and dead-letter replay.</summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="options">The Kafka transport settings.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder UseKafka(this IMessagingBuilder builder, KafkaTransportOptions options)
    {
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<KafkaTransport>();
        builder.Services.AddSingleton<IMessageTransport>(sp => sp.GetRequiredService<KafkaTransport>());
        builder.Services.AddSingleton<IRequestReplyTransport>(sp => sp.GetRequiredService<KafkaTransport>());
        builder.Services.AddSingleton<IDeadLetterTransport>(sp => sp.GetRequiredService<KafkaTransport>());
        return builder;
    }
}
