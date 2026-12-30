using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;

namespace DarkPeak.Functional.Messaging.Contracts;

/// <summary>
/// What a transport contract suite needs from a concrete transport: the transport itself, a fresh queue per test and the time a broker
/// needs. A provider's test project links this folder, implements this interface for its broker (or a fake of it) and derives from
/// <see cref="TransportContract"/>; the in-memory transport runs the same suite.
/// </summary>
public interface ITransportHarness : IAsyncDisposable
{
    /// <summary>Gets the transport under test.</summary>
    IMessageTransport Transport { get; }

    /// <summary>Gets the transport's reply capability. Every transport has one.</summary>
    IRequestReplyTransport RequestReply { get; }

    /// <summary>Gets the transport's dead-letter capability. Every transport has one.</summary>
    IDeadLetterTransport DeadLetters { get; }

    /// <summary>Declares an empty queue (or topic) that no other test uses and returns its name. It need not support ordering.</summary>
    /// <returns>The queue name.</returns>
    string NewQueue();

    /// <summary>
    /// Declares an empty queue (or topic) that supports ordering by key and returns its name: an SQS FIFO queue, a Service Bus queue with
    /// sessions, a Kafka topic. Brokers where every queue orders return what <see cref="NewQueue"/> does.
    /// </summary>
    /// <returns>The queue name.</returns>
    string NewOrderedQueue();

    /// <summary>
    /// Gets a value indicating whether the transport holds a message back for <see cref="OutboundMessage.DeliverAfter"/> on a queue from
    /// <see cref="NewQueue"/>; <c>true</c> by default. A transport that cannot (RabbitMQ without a delay plugin, Kafka) says <c>false</c>, and
    /// the suite then asserts that the send fails with <see cref="PublishError.DeliverAfterUnsupportedCode"/> and that nothing is delivered,
    /// rather than skipping the test. A delay on an ordered queue is not part of the contract: a transport may refuse it with the same code.
    /// </summary>
    bool SupportsDeliverAfter => true;

    /// <summary>Gets a destination <see cref="IMessageTransport.SendAsync"/> must reject, or <c>null</c> when the broker creates destinations on demand.</summary>
    string? UnroutableDestination { get; }

    /// <summary>Gets how long to wait for something that must happen: a delivery, a dead letter, a reply.</summary>
    TimeSpan Patience { get; }

    /// <summary>Gets how long to wait to be satisfied that something does not happen.</summary>
    TimeSpan Quiet { get; }

    /// <summary>Gets a delay the broker honours to within a fraction (a few hundred milliseconds in memory, a couple of seconds on SQS).</summary>
    TimeSpan ShortDelay { get; }
}

/// <summary>Records the deliveries a consumer receives and answers them from a script. Shared by the contract suites.</summary>
public sealed class Probe
{
    private readonly ITransportHarness _harness;
    private readonly Func<Delivery, int, CancellationToken, Task<Disposition>> _answer;
    private readonly Channel<Delivery> _arrivals = Channel.CreateUnbounded<Delivery>();
    private readonly ConcurrentQueue<Delivery> _seen = new();
    private int _calls;

    /// <summary>Initializes a new instance of the <see cref="Probe"/> class.</summary>
    /// <param name="harness">The harness, for its timeouts.</param>
    /// <param name="answer">Called with the delivery and its 1-based call number; acknowledges by default.</param>
    public Probe(ITransportHarness harness, Func<Delivery, int, CancellationToken, Task<Disposition>>? answer = null)
    {
        _harness = harness;
        _answer = answer ?? ((_, _, _) => Task.FromResult<Disposition>(new Acknowledge()));
        Processor = HandleAsync;
    }

    /// <summary>Gets the processor to hand to the transport.</summary>
    public DeliveryProcessor Processor { get; }

    /// <summary>Gets every delivery seen so far, in the order the processor was invoked.</summary>
    public IReadOnlyList<Delivery> Seen => [.. _seen];

    /// <summary>Waits for the next delivery, or fails the test after <see cref="ITransportHarness.Patience"/>.</summary>
    /// <returns>The delivery.</returns>
    public async Task<Delivery> NextAsync()
    {
        using var timeout = new CancellationTokenSource(_harness.Patience);
        try
        {
            return await _arrivals.Reader.ReadAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"No delivery within {_harness.Patience}; {_seen.Count} seen so far.");
        }
    }

    /// <summary>Waits <see cref="ITransportHarness.Quiet"/> for a delivery and says whether one came.</summary>
    /// <returns><c>true</c> when a delivery arrived.</returns>
    public async Task<bool> ArrivesAsync()
    {
        using var timeout = new CancellationTokenSource(_harness.Quiet);
        try
        {
            await _arrivals.Reader.ReadAsync(timeout.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<Disposition> HandleAsync(Delivery delivery, CancellationToken cancellationToken)
    {
        _seen.Enqueue(delivery);
        var call = Interlocked.Increment(ref _calls);
        _arrivals.Writer.TryWrite(delivery);
        return await _answer(delivery, call, cancellationToken);
    }
}

/// <summary>Helpers the transport contract tests share.</summary>
public static class ContractSupport
{
    /// <summary>Builds a small JSON message for a queue.</summary>
    /// <param name="queue">The destination.</param>
    /// <param name="id">The logical message id.</param>
    /// <param name="orderingKey">The ordering key, if any.</param>
    /// <returns>The message.</returns>
    public static OutboundMessage Message(string queue, string id, string? orderingKey = null) => new()
    {
        Destination = queue,
        MessageId = id,
        Type = "contract.test",
        ContentType = "application/json",
        Body = Encoding.UTF8.GetBytes($$"""{"id":"{{id}}"}"""),
        OrderingKey = orderingKey,
    };

    /// <summary>Sends a message and fails the test when the transport reports a failure.</summary>
    /// <param name="harness">The harness.</param>
    /// <param name="message">The message.</param>
    /// <returns>A task that completes once the broker confirmed the message.</returns>
    public static async Task SendAsync(this ITransportHarness harness, OutboundMessage message)
    {
        var sent = await harness.Transport.SendAsync(message, CancellationToken.None);
        if (sent is Failure<Unit, Error>(var error))
            throw new InvalidOperationException($"Sending {message.MessageId} failed: {Describe(error)}");
    }

    /// <summary>Starts a consumer and fails the test when it cannot start.</summary>
    /// <param name="harness">The harness.</param>
    /// <param name="endpoint">The endpoint.</param>
    /// <param name="processor">The processor.</param>
    /// <returns>The consumer handle.</returns>
    public static async Task<IConsumerHandle> StartAsync(this ITransportHarness harness, ConsumeEndpoint endpoint, DeliveryProcessor processor)
    {
        var started = await harness.Transport.StartConsumingAsync(endpoint, processor, CancellationToken.None);
        return started switch
        {
            Success<IConsumerHandle, Error>(var handle) => handle,
            Failure<IConsumerHandle, Error>(var error) =>
                throw new InvalidOperationException($"The consumer did not start: {Describe(error)}"),
        };
    }

    // The code carries the broker's reason (a Kafka ErrorCode, for example), which the message alone may not.
    private static string Describe(Error error) =>
        $"{error.GetType().Name} ({error.Code ?? "no code"}) {error.Message}";

    /// <summary>Polls until a condition holds or <see cref="ITransportHarness.Patience"/> runs out.</summary>
    /// <typeparam name="T">The type of the value the condition inspects.</typeparam>
    /// <param name="harness">The harness.</param>
    /// <param name="read">Reads the current value.</param>
    /// <param name="done">Says whether the value is what the test waits for.</param>
    /// <returns>The last value read, which satisfies <paramref name="done"/> unless time ran out.</returns>
    public static async Task<T> UntilAsync<T>(this ITransportHarness harness, Func<Task<T>> read, Func<T, bool> done)
    {
        using var timeout = new CancellationTokenSource(harness.Patience);
        var value = await read();
        while (!done(value) && !timeout.IsCancellationRequested)
        {
            await Task.Delay(50);
            value = await read();
        }

        return value;
    }
}
