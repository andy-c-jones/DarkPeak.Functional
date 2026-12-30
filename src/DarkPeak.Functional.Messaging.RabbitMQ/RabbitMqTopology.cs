using RabbitMQ.Client;

namespace DarkPeak.Functional.Messaging.RabbitMQ;

internal sealed class RabbitMqTopology(bool declareQueues, bool useQuorumQueues)
{
    internal const string DirectReply = "amq.rabbitmq.reply-to";

    internal static string DeadLetters(string queue) => $"{queue}.dead-letter";

    internal async Task DeclareAsync(IChannel channel, ConsumeEndpoint endpoint, CancellationToken token)
    {
        if (!declareQueues)
        {
            await channel.QueueDeclarePassiveAsync(endpoint.Queue, token);
            return;
        }

        var dead = DeadLetters(endpoint.Queue);
        await channel.QueueDeclareAsync(dead, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "classic" }, cancellationToken: token);
        var arguments = new Dictionary<string, object?>
        {
            ["x-queue-type"] = useQuorumQueues ? "quorum" : "classic",
            ["x-dead-letter-exchange"] = "",
            ["x-dead-letter-routing-key"] = dead,
        };
        if (endpoint.Ordered)
            arguments["x-single-active-consumer"] = true;
        if (useQuorumQueues)
        {
            arguments["x-delivery-limit"] = (int)Math.Min(int.MaxValue, 10L * endpoint.MaxDeliveryAttempts);
            arguments["x-dead-letter-strategy"] = "at-least-once";
            arguments["x-overflow"] = "reject-publish";
        }

        await channel.QueueDeclareAsync(endpoint.Queue, durable: true, exclusive: false, autoDelete: false,
            arguments, cancellationToken: token);
    }

    internal async Task<string> DelayQueueAsync(IChannel channel, string queue, TimeSpan delay, CancellationToken token)
    {
        // Fixed TTL per queue avoids a long delay at the head blocking a shorter one. Round up to
        // 250 ms, 500 ms, 1 s, 2 s, ... so jitter does not create a queue for each distinct delay.
        long milliseconds = 250;
        while (milliseconds < delay.TotalMilliseconds)
            milliseconds *= 2;

        var tier = FormattableString.Invariant($"{queue}.retry.{milliseconds}");
        if (declareQueues)
        {
            // A classic queue's default dead-letter transfer can lose an expired copy if the target is down.
            await channel.QueueDeclareAsync(tier, durable: true, exclusive: false, autoDelete: false,
                arguments: new Dictionary<string, object?>
                {
                    ["x-queue-type"] = "quorum",
                    ["x-message-ttl"] = milliseconds,
                    ["x-dead-letter-exchange"] = "",
                    ["x-dead-letter-routing-key"] = queue,
                    ["x-dead-letter-strategy"] = "at-least-once",
                    ["x-overflow"] = "reject-publish",
                }, cancellationToken: token);
        }

        return tier;
    }
}
