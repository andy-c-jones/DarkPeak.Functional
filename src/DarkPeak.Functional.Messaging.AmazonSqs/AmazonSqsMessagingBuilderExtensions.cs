using Amazon;
using Amazon.SQS;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.AmazonSqs;

/// <summary>Registers the Amazon SQS transport.</summary>
public static class AmazonSqsMessagingBuilderExtensions
{
    /// <summary>
    /// Uses Amazon SQS, with the <see cref="IAmazonSQS"/> that is registered in the container, if there is one, and otherwise with a client
    /// the transport creates from <see cref="SqsOptions.Region"/> and <see cref="SqsOptions.ServiceUrl"/> and the AWS SDK's default
    /// credentials. One <see cref="SqsTransport"/> is registered as <see cref="IMessageTransport"/>, <see cref="IRequestReplyTransport"/>
    /// and <see cref="IDeadLetterTransport"/>.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="configure">Changes the <see cref="SqsOptions"/>; the defaults suit a production queue.</param>
    /// <returns>The builder, for chaining.</returns>
    /// <remarks>
    /// A client the transport creates is disposed with it. A client from the container is not, because the container owns it.
    /// </remarks>
    public static IMessagingBuilder UseAmazonSqs(this IMessagingBuilder builder, Action<SqsOptions>? configure = null) =>
        Register(builder, configure, client: null, factory: null);

    /// <summary>Uses Amazon SQS with a client the caller owns, which the transport never disposes.</summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="client">The Amazon SQS client.</param>
    /// <param name="configure">Changes the <see cref="SqsOptions"/>; the defaults suit a production queue.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder UseAmazonSqs(this IMessagingBuilder builder, IAmazonSQS client, Action<SqsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        return Register(builder, configure, client, factory: null);
    }

    /// <summary>Uses Amazon SQS with a client that the factory returns once, when the transport is first resolved, and that the transport never disposes.</summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="clientFactory">Returns the Amazon SQS client.</param>
    /// <param name="configure">Changes the <see cref="SqsOptions"/>; the defaults suit a production queue.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder UseAmazonSqs(
        this IMessagingBuilder builder, Func<IServiceProvider, IAmazonSQS> clientFactory, Action<SqsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(clientFactory);
        return Register(builder, configure, client: null, clientFactory);
    }

    private static IMessagingBuilder Register(
        IMessagingBuilder builder, Action<SqsOptions>? configure, IAmazonSQS? client, Func<IServiceProvider, IAmazonSQS>? factory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new SqsOptions();
        configure?.Invoke(options);
        if (options.Validate() is { } problem)
            throw new ArgumentException(problem, nameof(configure));

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(services => Create(services, options, client, factory));
        builder.Services.AddSingleton<IMessageTransport>(services => services.GetRequiredService<SqsTransport>());
        builder.Services.AddSingleton<IRequestReplyTransport>(services => services.GetRequiredService<SqsTransport>());
        builder.Services.AddSingleton<IDeadLetterTransport>(services => services.GetRequiredService<SqsTransport>());
        return builder;
    }

    private static SqsTransport Create(
        IServiceProvider services, SqsOptions options, IAmazonSQS? client, Func<IServiceProvider, IAmazonSQS>? factory)
    {
        var loggerFactory = services.GetService<ILoggerFactory>();
        var time = services.GetRequiredService<TimeProvider>();
        var supplied = client ?? factory?.Invoke(services) ?? services.GetService<IAmazonSQS>();
        return supplied is null
            ? new SqsTransport(CreateClient(options), options, loggerFactory, time, ownsClient: true)
            : new SqsTransport(supplied, options, loggerFactory, time);
    }

    private static AmazonSQSClient CreateClient(SqsOptions options)
    {
        var config = new AmazonSQSConfig();
        if (!string.IsNullOrWhiteSpace(options.ServiceUrl))
        {
            config.ServiceURL = options.ServiceUrl;
            config.AuthenticationRegion = string.IsNullOrWhiteSpace(options.Region) ? "us-east-1" : options.Region;
        }
        else if (!string.IsNullOrWhiteSpace(options.Region))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region);
        }

        return new AmazonSQSClient(config);
    }
}
