using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DarkPeak.Functional.Messaging.InMemory;

/// <summary>Registers the in-memory transport and outbox store.</summary>
public static class InMemoryMessagingBuilderExtensions
{
    /// <summary>
    /// Uses the in-memory transport, registered as <see cref="IMessageTransport"/>, <see cref="IRequestReplyTransport"/> and
    /// <see cref="IDeadLetterTransport"/>. Resolve <see cref="InMemoryTransport"/> itself to inspect the queues in a test.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder UseInMemory(this IMessagingBuilder builder)
    {
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(sp => new InMemoryTransport(sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<IMessageTransport>(sp => sp.GetRequiredService<InMemoryTransport>());
        builder.Services.AddSingleton<IRequestReplyTransport>(sp => sp.GetRequiredService<InMemoryTransport>());
        builder.Services.AddSingleton<IDeadLetterTransport>(sp => sp.GetRequiredService<InMemoryTransport>());
        return builder;
    }

    /// <summary>
    /// Uses the in-memory outbox store, registered as <see cref="IOutboxStore"/>. Resolve <see cref="InMemoryOutboxStore"/> itself to
    /// stage entries with <see cref="InMemoryOutboxStore.Add"/>.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IMessagingBuilder UseInMemoryOutbox(this IMessagingBuilder builder)
    {
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(sp => new InMemoryOutboxStore(sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<IOutboxStore>(sp => sp.GetRequiredService<InMemoryOutboxStore>());
        return builder;
    }
}
