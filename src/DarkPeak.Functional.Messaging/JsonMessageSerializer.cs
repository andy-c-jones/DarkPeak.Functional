using System.Text.Json;
using DarkPeak.Functional.Extensions;

namespace DarkPeak.Functional.Messaging;

/// <summary>
/// The default <see cref="IMessageSerializer"/>: <c>System.Text.Json</c> with the web defaults and the messaging error types registered, so a
/// <see cref="Result{T, TError}"/> failure can cross the wire in a reply. Bad input is a <c>Result</c>, never an exception.
/// </summary>
/// <param name="options">The serializer options. Register further error types on them, for example with <c>AddHttpErrorTypes()</c>, when replies may carry them.</param>
public sealed class JsonMessageSerializer(JsonSerializerOptions options) : IMessageSerializer
{
    /// <summary>Gets a serializer with the web defaults and <c>AddMessagingErrorTypes()</c>.</summary>
    public static JsonMessageSerializer Default { get; } =
        new(new JsonSerializerOptions(JsonSerializerDefaults.Web).AddMessagingErrorTypes());

    /// <inheritdoc />
    public string ContentType => "application/json";

    /// <inheritdoc />
    public Result<ReadOnlyMemory<byte>, Error> Serialize<TMessage>(TMessage message)
    {
        try
        {
            return Result.Success<ReadOnlyMemory<byte>, Error>(JsonSerializer.SerializeToUtf8Bytes(message, options));
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            return Result.Failure<ReadOnlyMemory<byte>, Error>(
                new PublishError { Message = $"{typeof(TMessage).Name} could not be serialized.", Code = "SERIALIZATION" });
        }
    }

    /// <inheritdoc />
    public Result<TMessage, Error> Deserialize<TMessage>(ReadOnlyMemory<byte> body)
    {
        try
        {
            return JsonSerializer.Deserialize<TMessage>(body.Span, options) is { } message
                ? Result.Success<TMessage, Error>(message)
                : Result.Failure<TMessage, Error>(Malformed(null));
        }
        catch (JsonException exception)
        {
            return Result.Failure<TMessage, Error>(Malformed(exception));
        }
    }

    private DeserializationError Malformed(JsonException? exception) => new()
    {
        Message = "The payload is not a valid message.",
        Code = "DESERIALIZATION",
        ContentType = ContentType,
        Path = exception?.Path,
        LineNumber = exception?.LineNumber,
        BytePositionInLine = exception?.BytePositionInLine,
    };
}

internal static class Guarded
{
    // The exception boundary sits inside the policy, so an unexpected exception is an InternalError that the retry policy sees like any
    // other failure. Cancellation is the exception: it propagates.
    internal static async Task<Result<T, Error>> RunAsync<T>(
        ResiliencePolicy<Error>? policy,
        Func<CancellationToken, Task<Result<T, Error>>> call,
        CancellationToken abort,
        Action<Exception>? onThrown = null)
    {
        async Task<Result<T, Error>> run(CancellationToken cancellationToken)
        {
            try
            {
                return await call(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                onThrown?.Invoke(exception);
                return Result.Failure<T, Error>(new InternalError
                {
                    Message = exception.Message,
                    ExceptionType = exception.GetType().Name,
                });
            }
        }

        return policy is null ? await run(abort) : await policy.ExecuteAsync(run, abort);
    }
}
