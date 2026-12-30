using Azure.Core;
using Confluent.Kafka;
using DarkPeak.Functional.Messaging;
using DarkPeak.Functional.Messaging.AzureServiceBus;
using DarkPeak.Functional.Messaging.Kafka;
using DarkPeak.Functional.Messaging.RabbitMQ;
using Examples.Messaging;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;

namespace Examples.MessagingProviders;

// The consumers, publishers and handlers are the same for every provider: only the Use... line changes.
public static class ProviderRegistration
{
    // Start consumers before sending: the consumer declares its queue, and a send to a queue that does not exist yet
    // fails with a PublishError (mandatory publishing), it is never dropped silently.
    // With declareQueues: false, create the queues, the dead-letter queue and the retry queues yourself (see the providers reference).
    public static IServiceCollection AddRabbitMqMessaging(this IServiceCollection services, Uri broker) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseRabbitMQ(new ConnectionFactory { Uri = broker }, declareQueues: true, useQuorumQueues: true)
            .MapPublisher<OrderPlaced>("orders")
            .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with { Queue = "orders" }));

    // Source topics must exist. With DeclareTopology (the default) the transport creates the retry topics, the
    // dead-letter topic and the reply topic. Kafka cannot delay a message, so DeliverAfter is rejected.
    public static IServiceCollection AddKafkaMessaging(this IServiceCollection services, string bootstrapServers) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseKafka(new KafkaTransportOptions
            {
                Client = new ClientConfig { BootstrapServers = bootstrapServers },
                GroupIdPrefix = "billing-",
            })
            .MapPublisher<OrderPlaced>("orders")
            .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with { Queue = "orders" }));

    // Every queue must exist: the transport never creates one. An ordered consumer reads a session-enabled queue, and request/reply
    // needs a session-enabled reply queue with a short time to live. The credential needs Send and Listen on the queues it uses.
    // DeliverAfter is scheduled natively, except for a message that has an ordering key, which is rejected.
    public static IServiceCollection AddServiceBusMessaging(this IServiceCollection services, string fullyQualifiedNamespace, TokenCredential credential) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseAzureServiceBus(fullyQualifiedNamespace, credential, options => options with { ReplyQueue = "replies" })
            .MapPublisher<OrderPlaced>("orders")
            .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with { Queue = "orders" }));

    // With a connection string the transport creates the client; the defaults suit a namespace whose queues exist.
    public static IServiceCollection AddServiceBusMessaging(this IServiceCollection services, string connectionString) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseAzureServiceBus(connectionString)
            .MapPublisher<OrderPlaced>("orders")
            .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with { Queue = "orders" }));
}
