using System.Diagnostics;
using System.Text;

namespace DarkPeak.Functional.Messaging.Contracts;

/// <summary>
/// What every <see cref="IMessageTransport"/> must do, as tests. Derive from it in a test project that links this folder, create the
/// harness for the broker, and the whole suite runs against it. The suite checks the transport through the SPI alone: it never looks inside
/// a broker, so the same tests pass on the in-memory transport and on RabbitMQ, Service Bus, SQS and Kafka.
/// </summary>
public abstract class TransportContract
{
    /// <summary>Creates the harness for one test. It is disposed when the test ends.</summary>
    /// <returns>The harness.</returns>
    protected abstract Task<ITransportHarness> CreateHarnessAsync();

    private static ConsumeEndpoint Endpoint(string queue, int concurrency = 1, bool ordered = false, int window = 1) => new()
    {
        Queue = queue,
        Name = queue,
        MaxConcurrency = concurrency,
        Ordered = ordered,
        MaxInFlightPerKey = window,
    };

    [Test]
    public async Task Deliver_a_sent_message_with_everything_the_publisher_set()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewQueue();
        var probe = new Probe(harness);
        await using var consumer = await harness.StartAsync(Endpoint(queue), probe.Processor);

        await harness.SendAsync(ContractSupport.Message(queue, "m-1") with
        {
            CorrelationId = "corr-1",
            Headers = new Dictionary<string, string>
            {
                [MessagingHeaders.TraceParent] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
                ["x-tenant"] = "acme",
            },
        });

        var delivery = await probe.NextAsync();
        await Assert.That(delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(delivery.Type).IsEqualTo("contract.test");
        await Assert.That(delivery.CorrelationId).IsEqualTo("corr-1");
        await Assert.That(delivery.ContentType).IsEqualTo("application/json");
        await Assert.That(delivery.Source).IsEqualTo(queue);
        await Assert.That(delivery.DeliveryAttempt).IsEqualTo(1);
        await Assert.That(Encoding.UTF8.GetString(delivery.Body.Span)).IsEqualTo("""{"id":"m-1"}""");
        await Assert.That(delivery.Headers[MessagingHeaders.TraceParent]).IsEqualTo("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");
        await Assert.That(delivery.Headers["x-tenant"]).IsEqualTo("acme");
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
    }

    [Test]
    public async Task Not_redeliver_an_acknowledged_message()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewQueue();
        var probe = new Probe(harness);
        await using var consumer = await harness.StartAsync(Endpoint(queue), probe.Processor);

        await harness.SendAsync(ContractSupport.Message(queue, "m-1"));
        await probe.NextAsync();

        await Assert.That(await probe.ArrivesAsync()).IsFalse();
    }

    [Test]
    public async Task Count_every_redelivery_including_immediate_ones()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewQueue();
        var probe = new Probe(harness, (_, call, _) => Task.FromResult<Disposition>(call < 3 ? new Redeliver(null) : new Acknowledge()));
        await using var consumer = await harness.StartAsync(Endpoint(queue), probe.Processor);

        await harness.SendAsync(ContractSupport.Message(queue, "m-1"));

        var attempts = new List<int>();
        for (var i = 0; i < 3; i++)
            attempts.Add((await probe.NextAsync()).DeliveryAttempt);

        await Assert.That(attempts).IsEquivalentTo([1, 2, 3], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(await probe.ArrivesAsync()).IsFalse();
    }

    [Test]
    public async Task Wait_for_the_redelivery_delay_before_delivering_again()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewQueue();
        var probe = new Probe(harness, (_, call, _) => Task.FromResult<Disposition>(call == 1 ? new Redeliver(harness.ShortDelay) : new Acknowledge()));
        await using var consumer = await harness.StartAsync(Endpoint(queue), probe.Processor);

        await harness.SendAsync(ContractSupport.Message(queue, "m-1"));
        await probe.NextAsync();
        var firstSeen = Stopwatch.StartNew();
        var second = await probe.NextAsync();

        await Assert.That(second.DeliveryAttempt).IsEqualTo(2);
        await Assert.That(firstSeen.Elapsed).IsGreaterThanOrEqualTo(harness.ShortDelay * 0.8);
    }

    [Test]
    public async Task Hold_a_message_back_until_its_delivery_delay_has_passed_or_refuse_it_explicitly()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewQueue();
        var probe = new Probe(harness);
        await using var consumer = await harness.StartAsync(Endpoint(queue), probe.Processor);
        var message = ContractSupport.Message(queue, "m-1") with { DeliverAfter = harness.ShortDelay };

        if (harness.SupportsDeliverAfter)
        {
            var sent = Stopwatch.StartNew();
            await harness.SendAsync(message);
            await probe.NextAsync();

            await Assert.That(sent.Elapsed).IsGreaterThanOrEqualTo(harness.ShortDelay * 0.8);
            return;
        }

        var refused = await harness.Transport.SendAsync(message, CancellationToken.None);

        await Assert.That(refused is Failure<Unit, Error>(PublishError { Code: PublishError.DeliverAfterUnsupportedCode })).IsTrue();
        await Assert.That(await probe.ArrivesAsync()).IsFalse();
    }

    [Test]
    public async Task Dead_letter_with_the_reason_and_the_error_and_never_deliver_again()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewQueue();
        var probe = new Probe(harness, (_, _, _) => Task.FromResult<Disposition>(
            new DeadLetter("Permanent: ValidationError", new ValidationError { Message = "the amount is negative" })));
        await using var consumer = await harness.StartAsync(Endpoint(queue), probe.Processor);

        await harness.SendAsync(ContractSupport.Message(queue, "m-1"));
        await probe.NextAsync();

        var peeked = await harness.UntilAsync(
            async () => (await harness.DeadLetters.PeekDeadLettersAsync(queue, 10, CancellationToken.None)).GetValueOrDefault([]),
            found => found.Count > 0);

        var dead = peeked.Single();
        await Assert.That(dead.Reason).IsEqualTo("Permanent: ValidationError");
        await Assert.That(dead.ErrorType).IsEqualTo(nameof(ValidationError));
        await Assert.That(dead.ErrorMessage).IsEqualTo("the amount is negative");
        await Assert.That(dead.OriginalQueue).IsEqualTo(queue);
        await Assert.That(dead.Delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(Encoding.UTF8.GetString(dead.Delivery.Body.Span)).IsEqualTo("""{"id":"m-1"}""");
        await Assert.That(await probe.ArrivesAsync()).IsFalse();
    }

    [Test]
    public async Task Let_dead_letters_be_removed_or_released()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewQueue();
        var probe = new Probe(harness, (_, _, _) => Task.FromResult<Disposition>(new DeadLetter("Test", new InternalError { Message = "x" })));
        await using var consumer = await harness.StartAsync(Endpoint(queue), probe.Processor);

        await harness.SendAsync(ContractSupport.Message(queue, "m-1"));
        await harness.SendAsync(ContractSupport.Message(queue, "m-2"));
        await probe.NextAsync();
        await probe.NextAsync();
        await harness.UntilAsync(
            async () => (await harness.DeadLetters.PeekDeadLettersAsync(queue, 10, CancellationToken.None)).GetValueOrDefault([]),
            found => found.Count == 2);

        var received = await harness.DeadLetters.ReceiveDeadLettersAsync(queue, 10, CancellationToken.None);
        var leases = ((Success<IReadOnlyList<IDeadLetterLease>, Error>)received).Value;
        await Assert.That(leases.Count).IsEqualTo(2);

        var removed = leases.Single(lease => lease.Message.Delivery.MessageId == "m-1");
        var released = leases.Single(lease => lease.Message.Delivery.MessageId == "m-2");
        await Assert.That((await removed.RemoveAsync(CancellationToken.None)).IsSuccess).IsTrue();
        await Assert.That((await released.ReleaseAsync(CancellationToken.None)).IsSuccess).IsTrue();

        var left = await harness.UntilAsync(
            async () => (await harness.DeadLetters.PeekDeadLettersAsync(queue, 10, CancellationToken.None)).GetValueOrDefault([]),
            found => found.Count == 1);
        await Assert.That(left.Select(dead => dead.Delivery.MessageId)).IsEquivalentTo(["m-2"]);
    }

    [Test]
    public async Task Never_exceed_the_concurrency_of_the_endpoint_and_use_it()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewQueue();
        int running = 0, highest = 0;
        var probe = new Probe(harness, async (_, _, _) =>
        {
            var now = Interlocked.Increment(ref running);
            int seen;
            while (now > (seen = Volatile.Read(ref highest)) && Interlocked.CompareExchange(ref highest, now, seen) != seen)
            {
            }

            await Task.Delay(150);
            Interlocked.Decrement(ref running);
            return new Acknowledge();
        });
        await using var consumer = await harness.StartAsync(Endpoint(queue, concurrency: 3), probe.Processor);

        for (var i = 0; i < 9; i++)
            await harness.SendAsync(ContractSupport.Message(queue, $"m-{i}"));

        for (var i = 0; i < 9; i++)
            await probe.NextAsync();

        await Assert.That(highest).IsLessThanOrEqualTo(3);
        await Assert.That(highest).IsGreaterThanOrEqualTo(2);
    }

    [Test]
    public async Task Stop_delivering_while_paused_and_deliver_again_once_resumed()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewQueue();
        var probe = new Probe(harness);
        await using var consumer = await harness.StartAsync(Endpoint(queue), probe.Processor);

        await consumer.PauseAsync(CancellationToken.None);
        await harness.SendAsync(ContractSupport.Message(queue, "m-1"));

        await Assert.That(await probe.ArrivesAsync()).IsFalse();
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Paused);

        await consumer.ResumeAsync(CancellationToken.None);
        var delivery = await probe.NextAsync();

        await Assert.That(delivery.MessageId).IsEqualTo("m-1");
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Running);
    }

    [Test]
    public async Task Wait_for_the_delivery_in_flight_when_stopping_and_take_no_more()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewQueue();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new Probe(harness, async (_, _, _) =>
        {
            await release.Task;
            return new Acknowledge();
        });
        var consumer = await harness.StartAsync(Endpoint(queue), probe.Processor);

        await harness.SendAsync(ContractSupport.Message(queue, "m-1"));
        await probe.NextAsync();

        var stopping = consumer.StopAsync(CancellationToken.None);
        await Task.Delay(harness.Quiet);
        await Assert.That(stopping.IsCompleted).IsFalse();

        release.SetResult();
        await stopping.WaitAsync(harness.Patience);
        await harness.SendAsync(ContractSupport.Message(queue, "m-2"));

        await Assert.That(await probe.ArrivesAsync()).IsFalse();
        await Assert.That(probe.Seen.Count).IsEqualTo(1);
        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Stopped);
        await consumer.DisposeAsync();
    }

    [Test]
    public async Task Not_lose_a_message_when_the_processor_throws()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewQueue();
        var probe = new Probe(harness, (_, call, _) => call == 1
            ? throw new InvalidOperationException("the processor is broken")
            : Task.FromResult<Disposition>(new Acknowledge()));
        await using var consumer = await harness.StartAsync(Endpoint(queue), probe.Processor);

        await harness.SendAsync(ContractSupport.Message(queue, "m-1"));
        await probe.NextAsync();
        var again = await probe.NextAsync();

        await Assert.That(again.MessageId).IsEqualTo("m-1");
        await Assert.That(again.DeliveryAttempt).IsGreaterThanOrEqualTo(2);
    }

    [Test]
    public async Task Report_a_send_to_an_unroutable_destination_as_a_failure_not_an_exception()
    {
        await using var harness = await CreateHarnessAsync();
        if (harness.UnroutableDestination is not { } destination)
            return;

        var sent = await harness.Transport.SendAsync(ContractSupport.Message(destination, "m-1"), CancellationToken.None);

        await Assert.That(sent.IsFailure).IsTrue();
    }

    [Test]
    public async Task Send_a_batch_with_one_result_per_message()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewQueue();
        var probe = new Probe(harness);
        await using var consumer = await harness.StartAsync(Endpoint(queue), probe.Processor);

        var results = await harness.Transport.SendBatchAsync(
            [ContractSupport.Message(queue, "b-1"), ContractSupport.Message(queue, "b-2"), ContractSupport.Message(queue, "b-3")],
            CancellationToken.None);

        await Assert.That(results.Count).IsEqualTo(3);
        await Assert.That(results.All(result => result.IsSuccess)).IsTrue();

        var ids = new List<string>();
        for (var i = 0; i < 3; i++)
            ids.Add((await probe.NextAsync()).MessageId);

        await Assert.That(ids).IsEquivalentTo(["b-1", "b-2", "b-3"]);
    }

    [Test]
    public async Task Hand_the_messages_of_one_key_to_an_ordered_endpoint_one_at_a_time_in_publish_order()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewOrderedQueue();
        var gate = new object();
        var inFlight = new Dictionary<string, int>();
        var overlapped = false;
        var probe = new Probe(harness, async (delivery, _, _) =>
        {
            var key = delivery.OrderingKey!;
            lock (gate)
            {
                inFlight[key] = inFlight.GetValueOrDefault(key) + 1;
                overlapped |= inFlight[key] > 1;
            }

            await Task.Delay(20);
            lock (gate)
                inFlight[key]--;

            return new Acknowledge();
        });
        await using var consumer = await harness.StartAsync(Endpoint(queue, concurrency: 4, ordered: true), probe.Processor);

        for (var i = 1; i <= 4; i++)
        {
            await harness.SendAsync(ContractSupport.Message(queue, $"A{i}", orderingKey: "A"));
            await harness.SendAsync(ContractSupport.Message(queue, $"B{i}", orderingKey: "B"));
        }

        for (var i = 0; i < 8; i++)
            await probe.NextAsync();

        await Assert.That(overlapped).IsFalse();
        await Assert.That(probe.Seen.Where(d => d.OrderingKey == "A").Select(d => d.MessageId)).IsEquivalentTo(["A1", "A2", "A3", "A4"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(probe.Seen.Where(d => d.OrderingKey == "B").Select(d => d.MessageId)).IsEquivalentTo(["B1", "B2", "B3", "B4"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Keep_a_window_of_one_key_in_flight_in_publish_order_on_an_ordered_endpoint()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewOrderedQueue();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new Probe(harness, async (_, _, _) =>
        {
            await release.Task;
            return new Acknowledge();
        });

        // The key's messages are waiting before the consumer starts: a FIFO broker hands out the next messages of a group together only
        // when they are already there, so only a preloaded window shows that the transport really keeps several of one key in flight.
        for (var i = 1; i <= 4; i++)
            await harness.SendAsync(ContractSupport.Message(queue, $"A{i}", orderingKey: "A"));

        await using var consumer = await harness.StartAsync(Endpoint(queue, concurrency: 6, ordered: true, window: 3), probe.Processor);

        var window = new List<string>();
        for (var i = 0; i < 3; i++)
            window.Add((await probe.NextAsync()).MessageId);

        await Assert.That(window).IsEquivalentTo(["A1", "A2", "A3"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(await probe.ArrivesAsync()).IsFalse();

        // A message that arrives while the window is full waits behind the one that is already queued.
        await harness.SendAsync(ContractSupport.Message(queue, "A5", orderingKey: "A"));
        await Assert.That(await probe.ArrivesAsync()).IsFalse();

        release.SetResult();
        var rest = new List<string>();
        for (var i = 0; i < 2; i++)
            rest.Add((await probe.NextAsync()).MessageId);

        await Assert.That(rest).IsEquivalentTo(["A4", "A5"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Route_a_reply_to_the_requester_by_its_address_and_correlation_id()
    {
        await using var harness = await CreateHarnessAsync();
        var queue = harness.NewQueue();
        var replies = new Probe(harness);
        var opened = await harness.RequestReply.OpenReplyChannelAsync(replies.Processor, CancellationToken.None);
        await using var channel = ((Success<IReplyChannel, Error>)opened).Value;

        var responder = new Probe(harness, async (request, _, _) =>
        {
            await harness.SendAsync(new OutboundMessage
            {
                Destination = request.ReplyTo!.Destination,
                OrderingKey = request.ReplyTo.Session,
                MessageId = "reply-1",
                CorrelationId = request.CorrelationId,
                ContentType = "application/json",
                Body = Encoding.UTF8.GetBytes("""{"answer":42}"""),
                Headers = new Dictionary<string, string> { [MessagingHeaders.ReplyStatus] = "ok" },
            });
            return new Acknowledge();
        });
        await using var consumer = await harness.StartAsync(Endpoint(queue), responder.Processor);

        await harness.SendAsync(ContractSupport.Message(queue, "request-1") with { CorrelationId = "corr-7", ReplyTo = channel.Address });

        var request = await responder.NextAsync();
        var reply = await replies.NextAsync();

        await Assert.That(request.ReplyTo).IsEqualTo(channel.Address);
        await Assert.That(reply.CorrelationId).IsEqualTo("corr-7");
        await Assert.That(reply.Headers[MessagingHeaders.ReplyStatus]).IsEqualTo("ok");
        await Assert.That(Encoding.UTF8.GetString(reply.Body.Span)).IsEqualTo("""{"answer":42}""");
        await Assert.That(reply.OrderingKey).IsEqualTo(channel.Address.Session);
    }

    [Test]
    public async Task Give_each_reply_channel_its_own_address_and_keep_replies_apart()
    {
        await using var harness = await CreateHarnessAsync();
        var first = new Probe(harness);
        var second = new Probe(harness);
        await using var one = ((Success<IReplyChannel, Error>)await harness.RequestReply.OpenReplyChannelAsync(first.Processor, CancellationToken.None)).Value;
        await using var two = ((Success<IReplyChannel, Error>)await harness.RequestReply.OpenReplyChannelAsync(second.Processor, CancellationToken.None)).Value;

        await Assert.That(one.Address).IsNotEqualTo(two.Address);

        await harness.SendAsync(new OutboundMessage
        {
            Destination = one.Address.Destination,
            OrderingKey = one.Address.Session,
            MessageId = "reply-for-one",
            CorrelationId = "c-1",
            ContentType = "application/json",
            Body = Encoding.UTF8.GetBytes("{}"),
        });

        await Assert.That((await first.NextAsync()).CorrelationId).IsEqualTo("c-1");
        await Assert.That(await second.ArrivesAsync()).IsFalse();
    }

    [Test]
    public async Task Stop_listening_when_a_reply_channel_is_disposed()
    {
        await using var harness = await CreateHarnessAsync();
        var replies = new Probe(harness);
        var channel = ((Success<IReplyChannel, Error>)await harness.RequestReply.OpenReplyChannelAsync(replies.Processor, CancellationToken.None)).Value;
        var address = channel.Address;

        await channel.DisposeAsync();

        // A broker may refuse a send to a reply queue that no longer exists; either answer is fine, a late delivery is not.
        await harness.Transport.SendAsync(new OutboundMessage
        {
            Destination = address.Destination,
            OrderingKey = address.Session,
            MessageId = "late-reply",
            CorrelationId = "c-late",
            ContentType = "application/json",
            Body = Encoding.UTF8.GetBytes("{}"),
        }, CancellationToken.None);

        await Assert.That(await replies.ArrivesAsync()).IsFalse();
    }
}
