using Amazon.Runtime;
using Amazon.SQS;
using DarkPeak.Functional.Messaging;
using DarkPeak.Functional.Messaging.AmazonSqs;
using Examples.Messaging;
using Examples.MessagingOutbox;
using Examples.MessagingProviders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Skill.Tests;

// Compiling an example proves nothing about its registration. These run the messaging examples through a real container
// (ValidateOnBuild, ValidateScopes), start the hosted services and send real messages through the in-memory transport.
public sealed class MessagingExamplesShould
{
    sealed class RecordingBilling : IBilling
    {
        readonly TaskCompletionSource<OrderPlaced> charged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<OrderPlaced> Charged => charged.Task;

        public Task<Result<Unit, Error>> ChargeAsync(OrderPlaced order, CancellationToken cancellationToken)
        {
            charged.TrySetResult(order);
            return Task.FromResult(Result.Success<Unit, Error>(Unit.Value));
        }
    }

    sealed class FixedPrices : IPriceList
    {
        public Task<Option<Price>> FindAsync(string sku, CancellationToken cancellationToken) =>
            Task.FromResult(sku == "sku-1" ? Option.Some(new Price(sku, 9.99m)) : Option.None<Price>());
    }

    static async Task RunAsync(Action<IServiceCollection> register, Func<ServiceProvider, Task> test)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        register(services);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var hosted = provider.GetServices<IHostedService>().ToList();
        foreach (var service in hosted)
        {
            await service.StartAsync(CancellationToken.None);
        }

        try
        {
            var control = provider.GetRequiredService<IConsumerControl>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            foreach (var consumer in control.Consumers)
            {
                while (control.Status(consumer) is not Success<ConsumerStatus, Error>({ State: ConsumerState.Running }))
                {
                    await Task.Delay(10, timeout.Token);
                }
            }

            await test(provider);
        }
        finally
        {
            foreach (var service in hosted)
            {
                await service.StopAsync(CancellationToken.None);
            }
        }
    }

    [Test]
    public async Task Deliver_a_published_order_to_its_handler()
    {
        var billing = new RecordingBilling();

        await RunAsync(
            services => services.AddSingleton<IBilling>(billing).AddOrderMessaging(),
            async provider =>
            {
                var publisher = new OrderPublisher(provider.GetRequiredService<IMessagePublisher>());

                var published = await publisher.PlacedAsync(new OrderPlaced("o-1", "ada", 12m), CancellationToken.None);
                var charged = await billing.Charged.WaitAsync(TimeSpan.FromSeconds(10));

                await Assert.That(published is Success<Unit, Error>).IsTrue();
                await Assert.That(charged.OrderId).IsEqualTo("o-1");
            });
    }

    [Test]
    public async Task Answer_a_request_and_reply_with_the_final_error_for_an_unknown_sku()
    {
        await RunAsync(
            services => services.AddSingleton<IPriceList, FixedPrices>().AddPricing(),
            async provider =>
            {
                var client = new PriceClient(provider.GetRequiredService<IMessageRequester>());

                var known = await client.PriceOfAsync("sku-1", CancellationToken.None);
                var unknown = await client.PriceOfAsync("nope", CancellationToken.None);

                await Assert.That(known.GetValueOrThrow()).IsEqualTo(new Price("sku-1", 9.99m));
                await Assert.That(unknown is Failure<Price, Error>(NotFoundError)).IsTrue();
            });
    }

    [Test]
    public async Task Run_the_dead_letter_tools_against_a_real_container()
    {
        await RunAsync(
            services => services.AddDeadLetterTools().AddSingleton<DeadLetterTools>(),
            async provider =>
            {
                var tools = provider.GetRequiredService<DeadLetterTools>();

                var report = await tools.DryRunAsync(CancellationToken.None);

                await Assert.That(report.GetValueOrThrow()).IsEqualTo(new ReplayReport(0, 0, 0, 0, 0));
            });
    }

    [Test]
    public async Task Start_the_multi_type_ordered_and_batch_consumers_and_the_in_memory_outbox()
    {
        var billing = new RecordingBilling();

        await RunAsync(services => services.AddSingleton<IBilling>(billing).AddOrderEvents(), _ => Task.CompletedTask);
        await RunAsync(services => services.AddSingleton<IBilling>(billing).AddOrderedOrders(), _ => Task.CompletedTask);
        await RunAsync(services => services.AddOrderImport(), _ => Task.CompletedTask);
        await RunAsync(services => services.AddInMemoryOutbox(), _ => Task.CompletedTask);
    }

    // The SQS registrations are resolved without starting the consumers, because nothing listens on the address of the client.
    [Test]
    public async Task Resolve_the_sqs_registrations_through_a_real_container()
    {
        using var client = new AmazonSQSClient(
            new BasicAWSCredentials("key", "secret"),
            new AmazonSQSConfig { ServiceURL = "http://localhost:9", AuthenticationRegion = "us-east-1" });

        var registrations = new Action<IServiceCollection>[]
        {
            services => services.AddSingleton<IAmazonSQS>(client).AddSqsMessaging("eu-west-1"),
            services => services.AddProvisionedSqsMessaging(client),
        };

        foreach (var register in registrations)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IBilling>(new RecordingBilling());
            register(services);
            await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

            await Assert.That(provider.GetRequiredService<IMessageTransport>()).IsTypeOf<SqsTransport>();
            await Assert.That(provider.GetRequiredService<IMessagePublisher>()).IsNotNull();
            await Assert.That(provider.GetServices<IHostedService>().Any()).IsTrue();
        }
    }
}
