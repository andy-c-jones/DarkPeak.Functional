using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace DarkPeak.Functional.Messaging.RabbitMQ;

/// <summary>Registers the RabbitMQ transport and its capabilities.</summary>
public static class RabbitMqMessagingBuilderExtensions
{
    /// <summary>
    /// Uses RabbitMQ with separate publishing and receiving connections, created lazily. Keep automatic connection
    /// and topology recovery enabled on the factory. Start consumers before publishing to their queues.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="factory">The configured RabbitMQ connection factory.</param>
    /// <param name="declareQueues">
    /// Declare durable source and dead-letter queues at consumer startup and delay queues on demand.
    /// Otherwise provision them externally, including single-active-consumer on ordered queues.
    /// </param>
    /// <param name="useQuorumQueues">Declare quorum rather than classic source queues, with a broker delivery limit.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder UseRabbitMQ(this IMessagingBuilder builder, IConnectionFactory factory,
        bool declareQueues = true, bool useQuorumQueues = false)
    {
        ArgumentNullException.ThrowIfNull(factory);
        builder.Services.AddSingleton(sp => new RabbitMqTransport(factory, declareQueues, useQuorumQueues,
            sp.GetService<ILogger<RabbitMqTransport>>()));
        builder.Services.AddSingleton<IMessageTransport>(sp => sp.GetRequiredService<RabbitMqTransport>());
        builder.Services.AddSingleton<IRequestReplyTransport>(sp => sp.GetRequiredService<RabbitMqTransport>());
        builder.Services.AddSingleton<IDeadLetterTransport>(sp => sp.GetRequiredService<RabbitMqTransport>());
        return builder;
    }
}
