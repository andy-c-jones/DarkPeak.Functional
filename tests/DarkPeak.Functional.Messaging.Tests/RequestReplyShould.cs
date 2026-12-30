using DarkPeak.Functional.Messaging.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.Tests;

public sealed class RequestReplyShould
{
    private static Task<MessagingTestHost> StartAsync(PriceService service, Recorder recorder, int maxAttempts = 5) =>
        MessagingTestHost.StartAsync(
            builder => builder
                .MapPublisher<PriceQuery>("prices")
                .AddRequester()
                .AddRequestHandler<PriceQuery, Price, PriceHandler>(o => o with
                {
                    Queue = "prices",
                    MaxDeliveryAttempts = maxAttempts,
                    MaxConcurrency = 8,
                    RedeliveryBackoff = _ => TimeSpan.FromMilliseconds(5),
                    ShutdownGracePeriod = TimeSpan.FromSeconds(1),
                }),
            services => services.AddSingleton(service).AddSingleton(recorder));

    private static IMessageRequester Requester(MessagingTestHost host) => host.Services.GetRequiredService<IMessageRequester>();

    [Test]
    public async Task Return_the_response_of_the_handler()
    {
        await using var host = await StartAsync(new PriceService(), new Recorder());

        var price = await Requester(host).RequestAsync<PriceQuery, Price>(new PriceQuery("sku-1"));

        await Assert.That(price.GetValueOrThrow()).IsEqualTo(new Price("sku-1", 9.99m));
    }

    [Test]
    public async Task Return_the_final_error_the_handler_answers_with()
    {
        var service = new PriceService
        {
            Answer = query => Result.Failure<Price, Error>(new NotFoundError { Message = $"No price for {query.Sku}.", ResourceType = "Price", ResourceId = query.Sku }),
        };
        var recorder = new Recorder();
        await using var host = await StartAsync(service, recorder);

        var price = await Requester(host).RequestAsync<PriceQuery, Price>(new PriceQuery("gone"));
        await recorder.SettleAsync();

        var error = ((Failure<Price, Error>)price).Error;
        await Assert.That(error).IsTypeOf<NotFoundError>();
        await Assert.That(error.Message).IsEqualTo("No price for gone.");
        await Assert.That(((NotFoundError)error).ResourceId).IsEqualTo("gone");

        // A final answer is a reply, not a failure to retry: the handler ran once and nothing was dead-lettered.
        await Assert.That(recorder.Events).IsEquivalentTo(["gone#1"]);
        await Assert.That(host.Transport.DeadLetterCount("prices")).IsEqualTo(0);
    }

    [Test]
    public async Task Answer_a_request_that_keeps_failing_with_a_sanitized_error_when_it_is_dead_lettered()
    {
        var service = new PriceService
        {
            Answer = _ => Result.Failure<Price, Error>(new InternalError { Message = "connection string Password=hunter2", ExceptionType = "SqlException" }),
        };
        await using var host = await StartAsync(service, new Recorder(), maxAttempts: 2);

        var price = await Requester(host).RequestAsync<PriceQuery, Price>(new PriceQuery("sku"), new RequestOptions { Timeout = TimeSpan.FromSeconds(5) });

        var error = ((Failure<Price, Error>)price).Error;
        await Assert.That(error).IsTypeOf<InternalError>();
        await Assert.That(error.Message).DoesNotContain("hunter2");
        await Assert.That(host.Transport.DeadLetterCount("prices")).IsEqualTo(1);
    }

    [Test]
    public async Task Time_out_with_a_coded_timeout_error_when_nobody_answers()
    {
        await using var host = await MessagingTestHost.StartAsync(
            builder => builder.MapPublisher<PriceQuery>("prices").AddRequester());

        var price = await Requester(host).RequestAsync<PriceQuery, Price>(new PriceQuery("sku"), new RequestOptions { Timeout = TimeSpan.FromMilliseconds(150) });

        var error = ((Failure<Price, Error>)price).Error;
        await Assert.That(error).IsTypeOf<TimeoutError>();
        await Assert.That(error.Code).IsEqualTo("REPLY_TIMEOUT");
    }

    [Test]
    public async Task Drop_a_reply_that_arrives_after_the_caller_gave_up()
    {
        var recorder = new Recorder();
        var service = new PriceService();
        var slow = true;
        var gate = new SemaphoreSlim(0);
        service.Answer = query =>
        {
            if (slow)
                gate.Wait(TimeSpan.FromSeconds(5));

            return Result.Success<Price, Error>(new Price(query.Sku, 1m));
        };
        await using var host = await StartAsync(service, recorder);

        var late = await Requester(host).RequestAsync<PriceQuery, Price>(new PriceQuery("slow"), new RequestOptions { Timeout = TimeSpan.FromMilliseconds(150) });
        slow = false;
        gate.Release();
        await recorder.SettleAsync();
        var next = await Requester(host).RequestAsync<PriceQuery, Price>(new PriceQuery("fast"));

        await Assert.That(late.IsFailure).IsTrue();
        await Assert.That(next.GetValueOrThrow().Sku).IsEqualTo("fast");
        await Assert.That(host.Logs.Entries.Any(entry => entry.EventId == 215)).IsTrue();
    }

    [Test]
    public async Task Match_every_reply_to_its_own_request_when_many_are_in_flight()
    {
        var service = new PriceService { Answer = query => Result.Success<Price, Error>(new Price(query.Sku, query.Sku.Length)) };
        await using var host = await StartAsync(service, new Recorder());
        var requester = Requester(host);

        var answers = await Task.WhenAll(Enumerable.Range(1, 25).Select(n =>
            requester.RequestAsync<PriceQuery, Price>(new PriceQuery(new string('x', n)))));

        await Assert.That(answers.Select(answer => (int)answer.GetValueOrThrow().Amount).Order()).IsEquivalentTo(Enumerable.Range(1, 25));
    }

    [Test]
    public async Task Refuse_to_register_an_ordered_request_consumer()
    {
        await Assert.That(() => new ServiceCollection().AddDarkPeakMessaging(builder => builder
                .UseInMemory()
                .AddRequestHandler<PriceQuery, Price, PriceHandler>(o => o with { Queue = "prices", Ordered = true })))
            .Throws<ArgumentException>();
    }

    /// <summary>Intercepts the sends that carry a reply, and either refuses them or never lets them finish, like a requester that went away.</summary>
    private sealed class ReplyInterceptingTransport(InMemoryTransport inner, bool hang) : IMessageTransport
    {
        private int _replies;

        public int Replies => Volatile.Read(ref _replies);

        public string System => inner.System;

        public async Task<Result<Unit, Error>> SendAsync(OutboundMessage message, CancellationToken cancellationToken)
        {
            if (!message.Headers.ContainsKey(MessagingHeaders.ReplyStatus))
                return await inner.SendAsync(message, cancellationToken);

            Interlocked.Increment(ref _replies);
            if (hang)
                await Task.Delay(Timeout.Infinite, cancellationToken);

            return Result.Failure<Unit, Error>(new PublishError { Message = "the reply queue is gone", Destination = message.Destination });
        }

        public Task<Result<IConsumerHandle, Error>> StartConsumingAsync(
            ConsumeEndpoint endpoint, DeliveryProcessor process, CancellationToken cancellationToken) =>
            inner.StartConsumingAsync(endpoint, process, cancellationToken);
    }

    private static async Task<(MessagingTestHost Host, ReplyInterceptingTransport Transport, Recorder Recorder)> StartInterceptedAsync(bool hang)
    {
        var recorder = new Recorder();
        var service = new PriceService { Answer = _ => Result.Failure<Price, Error>(new InternalError { Message = "the price database is down" }) };
        var host = await MessagingTestHost.StartAsync(
            builder =>
            {
                builder.Services.AddSingleton<IMessageTransport>(sp => new ReplyInterceptingTransport(sp.GetRequiredService<InMemoryTransport>(), hang));
                builder
                    .MapPublisher<PriceQuery>("prices")
                    .AddRequester()
                    .AddRequestHandler<PriceQuery, Price, PriceHandler>(o => o with
                    {
                        Queue = "prices",
                        MaxDeliveryAttempts = 2,
                        RedeliveryBackoff = _ => TimeSpan.FromMilliseconds(5),
                        ShutdownGracePeriod = TimeSpan.FromMilliseconds(300),
                    });
            },
            services => services.AddSingleton(service).AddSingleton(recorder));

        return (host, (ReplyInterceptingTransport)host.Services.GetRequiredService<IMessageTransport>(), recorder);
    }

    [Test]
    public async Task Dead_letter_a_request_once_even_when_the_failure_reply_cannot_be_sent()
    {
        var (host, transport, recorder) = await StartInterceptedAsync(hang: false);
        await using var running = host;

        var price = await Requester(host).RequestAsync<PriceQuery, Price>(new PriceQuery("sku"), new RequestOptions { Timeout = TimeSpan.FromMilliseconds(500) });
        var events = await recorder.SettleAsync();

        // The requester is not told, so it runs into its timeout. The request is not handled again because the reply failed:
        // the dead letter stands, the refusal is logged and the reply is tried once.
        await Assert.That(((Failure<Price, Error>)price).Error.Code).IsEqualTo("REPLY_TIMEOUT");
        await Assert.That(events).IsEquivalentTo(["sku#1", "sku#2"]);
        await Assert.That(host.Transport.DeadLetterCount("prices")).IsEqualTo(1);
        await Assert.That(transport.Replies).IsEqualTo(1);
        await Assert.That(host.Logs.Entries.Count(entry => entry.EventId == 228)).IsEqualTo(1);
    }

    [Test]
    public async Task Keep_the_dead_letter_and_finish_when_the_failure_reply_never_completes_and_the_consumer_stops()
    {
        var (host, transport, _) = await StartInterceptedAsync(hang: true);
        var broker = host.Transport;
        var logs = host.Logs;

        var price = await Requester(host).RequestAsync<PriceQuery, Price>(new PriceQuery("sku"), new RequestOptions { Timeout = TimeSpan.FromMilliseconds(300) });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (transport.Replies == 0)
            await Task.Delay(10, timeout.Token);

        // The delivery is held up by the reply that never finishes: stopping must end it within the grace period, not wait for it.
        await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(((Failure<Price, Error>)price).Error.Code).IsEqualTo("REPLY_TIMEOUT");
        await Assert.That(broker.DeadLetterCount("prices")).IsEqualTo(1);
        await Assert.That(broker.Pending("prices")).IsEqualTo(0);
        await Assert.That(logs.Entries.Count(entry => entry.EventId == 228)).IsEqualTo(1);
    }
}
