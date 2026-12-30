using System.Text.RegularExpressions;
using DarkPeak.Functional.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging;

/// <summary>
/// Stable wire names for message types. A name is explicit, lower-case and dotted: no CLR type name can pass, because those contain commas,
/// spaces and equals signs (assembly-qualified names) or upper-case letters.
/// </summary>
internal sealed partial class MessageTypeMap
{
    private readonly Dictionary<Type, string> _names = [];
    private readonly Dictionary<string, Type> _types = [];

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,127}$")]
    private static partial Regex ValidName();

    internal static string Validate(string name) =>
        ValidName().IsMatch(name)
            ? name
            : throw new ArgumentException($"'{name}' is not a valid message type name: use lower-case letters, digits, '.', '_' and '-', at most 128 characters.");

    /// <summary>Registers a type and returns its primary wire name, or <c>null</c> when it has none (allowed only for a consumer with a single route).</summary>
    internal string? Register(Type type, string? explicitName)
    {
        var attribute = (MessageTypeAttribute?)Attribute.GetCustomAttribute(type, typeof(MessageTypeAttribute));
        var name = explicitName ?? attribute?.Name;
        if (name is null)
            return _names.GetValueOrDefault(type);

        Validate(name);
        if (_names.TryGetValue(type, out var existing) && existing != name)
            throw new InvalidOperationException($"{type.Name} is registered as '{existing}' and as '{name}'.");

        foreach (var key in new[] { name }.Concat(attribute?.Aliases.Select(Validate) ?? []))
        {
            if (_types.TryGetValue(key, out var owner) && owner != type)
                throw new InvalidOperationException($"The message type name '{key}' belongs to both {owner.Name} and {type.Name}.");

            _types[key] = type;
        }

        _names[type] = name;
        return name;
    }

    internal string? NameOf(Type type) => _names.GetValueOrDefault(type);

    internal Type? TypeOf(string name) => _types.GetValueOrDefault(name);

    /// <summary>
    /// Checks the wire type of a delivery against the one message type a consumer handles. A delivery that names no type is accepted; one
    /// that names another is an <see cref="UnknownMessageTypeError"/>, which is retried like any transient failure.
    /// </summary>
    internal UnknownMessageTypeError? Mismatch(Delivery delivery, Type expected) =>
        delivery.Type is { } name && TypeOf(name) != expected ? Unknown(name, "The consumer has no handler for the message type.") : null;

    internal static UnknownMessageTypeError Unknown(string? name, string message) => new()
    {
        Message = message,
        Code = "UNKNOWN_MESSAGE_TYPE",
        TypeName = name is { Length: > 128 } ? name[..128] : name,
    };
}

/// <summary>The inputs a route needs to handle one delivery.</summary>
internal sealed record RouteCall(
    Delivery Delivery,
    MessageContext Context,
    IServiceScopeFactory Scopes,
    IMessageSerializer Serializer,
    ResiliencePolicy<Error>? Resilience,
    ILogger Logger,
    CancellationToken Abort);

internal interface IRoute
{
    Type MessageType { get; }

    Task<Result<Unit, Error>> HandleAsync(RouteCall call);
}

internal sealed class EventRoute<TMessage> : IRoute
{
    public Type MessageType => typeof(TMessage);

    public Task<Result<Unit, Error>> HandleAsync(RouteCall call) =>
        call.Serializer.Deserialize<TMessage>(call.Delivery.Body).BindAsync(async message =>
        {
            // A scope per delivery: handlers may depend on scoped services such as a DbContext.
            await using var scope = call.Scopes.CreateAsyncScope();
            var handler = scope.ServiceProvider.GetRequiredService<IMessageHandler<TMessage>>();
            return await Guarded.RunAsync(
                call.Resilience,
                ct => handler.HandleAsync(message, call.Context, ct),
                call.Abort,
                exception => MessagingLogMessages.HandlerThrew(
                    call.Logger, exception, call.Context.MessageId, call.Context.Source, exception.GetType().Name));
        });
}

/// <summary>Collects the handlers of a consumer that serves several message types on one queue.</summary>
public interface IConsumerRoutes
{
    /// <summary>
    /// Adds a handler for a message type. The wire name is read from <see cref="MessageTypeAttribute"/> unless given here. A consumer with more
    /// than one route needs a name for each, because the sender says which type it sent by name.
    /// </summary>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <typeparam name="THandler">The handler, resolved from a new scope for every delivery.</typeparam>
    /// <param name="name">The wire name, when the type has no <see cref="MessageTypeAttribute"/>.</param>
    /// <returns>The same collection, for chaining.</returns>
    IConsumerRoutes Handle<TMessage, THandler>(string? name = null) where THandler : class, IMessageHandler<TMessage>;
}
