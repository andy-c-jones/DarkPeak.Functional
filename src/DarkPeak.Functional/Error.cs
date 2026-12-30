using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using DarkPeak.Functional.Json;

namespace DarkPeak.Functional;

/// <summary>
/// Base class for all application errors.
/// Use this as a discriminated union by inheriting for specific error types.
/// </summary>
/// <remarks>
/// Errors serialize to JSON with a <c>$type</c> discriminator. The error types in this package are registered
/// automatically; register other error types with
/// <see cref="JsonSerializerOptionsExtensions.AddErrorType{TError}"/>. When reading, an error whose discriminator
/// is missing or not registered becomes an <see cref="UnrecognizedError"/>.
/// </remarks>
[JsonPolymorphic(TypeClassifier = typeof(ErrorTypeClassifier))]
[JsonDerivedType(typeof(ValidationError), "validation")]
[JsonDerivedType(typeof(NotFoundError), "notFound")]
[JsonDerivedType(typeof(UnauthorizedError), "unauthorized")]
[JsonDerivedType(typeof(ForbiddenError), "forbidden")]
[JsonDerivedType(typeof(ConflictError), "conflict")]
[JsonDerivedType(typeof(ExternalServiceError), "externalService")]
[JsonDerivedType(typeof(BadRequestError), "badRequest")]
[JsonDerivedType(typeof(InternalError), "internal")]
[JsonDerivedType(typeof(TimeoutError), "timeout")]
[JsonDerivedType(typeof(BulkheadRejectedError), "bulkheadRejected")]
[JsonDerivedType(typeof(RateLimitError), "rateLimit")]
[JsonDerivedType(typeof(CircuitBreakerOpenError), "circuitBreakerOpen")]
[JsonDerivedType(typeof(UnrecognizedError), "unrecognized")]
public abstract record Error
{
    /// <summary>
    /// Gets or sets the error message.
    /// </summary>
    public required string Message { get; init; }

    /// <summary>
    /// Gets or sets an optional error code for categorization.
    /// </summary>
    public string? Code { get; init; }

    /// <summary>
    /// Gets or sets optional metadata for additional error information.
    /// </summary>
    /// <remarks>
    /// The error keeps its own read-only copy of the dictionary it is given, so changing that dictionary afterwards
    /// does not change the error, and the dictionary a reader gets back cannot be changed. The copy is shallow:
    /// the values are not cloned, so store values that do not change, such as strings, numbers and records.
    /// Values read back from JSON are <see cref="JsonElement"/>.
    /// </remarks>
    public IReadOnlyDictionary<string, object>? Metadata
    {
        get => _metadata;
        init => _metadata = ErrorDictionaries.Metadata(value);
    }

    private readonly IReadOnlyDictionary<string, object>? _metadata;
}

/// <summary>
/// Represents a validation error (HTTP 422).
/// </summary>
public sealed record ValidationError : Error
{
    /// <summary>
    /// Gets or sets field-specific validation errors, keyed by field name.
    /// </summary>
    /// <remarks>
    /// The error keeps its own read-only copy of the dictionary and of each field's messages, so changing the
    /// dictionary or arrays it was given does not change the error. Every read of a field returns a new copy of
    /// its messages, so changing an array that was read does not change the error either.
    /// </remarks>
    public IReadOnlyDictionary<string, string[]>? Errors
    {
        get => _errors;
        init => _errors = ErrorDictionaries.FieldErrors(value);
    }

    private readonly IReadOnlyDictionary<string, string[]>? _errors;
}

/// <summary>
/// Represents a resource not found error (HTTP 404).
/// </summary>
public sealed record NotFoundError : Error
{
    /// <summary>
    /// Gets or sets the type of resource that was not found.
    /// </summary>
    public string? ResourceType { get; init; }

    /// <summary>
    /// Gets or sets the identifier of the resource that was not found.
    /// </summary>
    public string? ResourceId { get; init; }
}

/// <summary>
/// Represents an unauthorized access error (HTTP 401).
/// </summary>
public sealed record UnauthorizedError : Error
{
    /// <summary>
    /// Gets or sets the reason for authorization failure.
    /// </summary>
    public string? Reason { get; init; }
}

/// <summary>
/// Represents a forbidden access error (HTTP 403).
/// </summary>
public sealed record ForbiddenError : Error
{
    /// <summary>
    /// Gets or sets the resource or action that was forbidden.
    /// </summary>
    public string? Resource { get; init; }
}

/// <summary>
/// Represents a conflict error, such as duplicate resources (HTTP 409).
/// </summary>
public sealed record ConflictError : Error
{
    /// <summary>
    /// Gets or sets the conflicting resource identifier.
    /// </summary>
    public string? ConflictingResource { get; init; }
}

/// <summary>
/// Represents an error from an external service or dependency.
/// </summary>
public sealed record ExternalServiceError : Error
{
    /// <summary>
    /// Gets or sets the name of the external service.
    /// </summary>
    public string? ServiceName { get; init; }

    /// <summary>
    /// Gets or sets the inner exception message from the external service.
    /// </summary>
    public string? InnerMessage { get; init; }
}

/// <summary>
/// Represents a bad request error (HTTP 400).
/// </summary>
public sealed record BadRequestError : Error
{
    /// <summary>
    /// Gets or sets the specific parameter or field that caused the error.
    /// </summary>
    public string? Parameter { get; init; }
}

/// <summary>
/// Represents a generic internal server error (HTTP 500).
/// Use sparingly - prefer specific error types.
/// </summary>
public sealed record InternalError : Error
{
    /// <summary>
    /// Gets or sets the exception type name if applicable.
    /// </summary>
    public string? ExceptionType { get; init; }
}

/// <summary>
/// Represents a timeout error when an operation exceeds its allowed duration.
/// </summary>
public sealed record TimeoutError : Error
{
    /// <summary>
    /// Gets or sets the duration the operation was allowed to run.
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// Gets or sets the actual elapsed time when the timeout occurred.
    /// </summary>
    public TimeSpan? Elapsed { get; init; }
}

/// <summary>
/// Represents an error when a bulkhead (concurrency limiter) rejects a request
/// because the maximum number of concurrent operations and queue size has been reached.
/// </summary>
public sealed record BulkheadRejectedError : Error
{
    /// <summary>
    /// Gets or sets the maximum number of concurrent operations allowed.
    /// </summary>
    public int? MaxConcurrency { get; init; }

    /// <summary>
    /// Gets or sets the maximum queue size.
    /// </summary>
    public int? MaxQueueSize { get; init; }
}

/// <summary>
/// The local quota was exhausted or a queued request reached its deadline.
/// </summary>
public sealed record RateLimitError : Error
{
    /// <summary>An estimated delay before retrying, when supplied by the limiter.</summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>
/// Represents an error read from JSON whose <c>$type</c> discriminator is missing or not registered,
/// for example an error type added by a newer version of the service that wrote the payload.
/// </summary>
/// <remarks>
/// <para>
/// The message, code and metadata are kept, and every other property of the payload is kept in
/// <see cref="AdditionalProperties"/>. The original discriminator is not available, because System.Text.Json
/// consumes it while selecting the type.
/// </para>
/// <para>
/// Register the error type with <see cref="JsonSerializerOptionsExtensions.AddErrorType{TError}"/> to read it as
/// its own type instead. Written back to JSON, this error uses the <c>unrecognized</c> discriminator, and its
/// additional properties are written beside <c>message</c> and <c>code</c>, where they were read.
/// </para>
/// </remarks>
public sealed record UnrecognizedError : Error, IJsonOnDeserializing, IJsonOnDeserialized
{
    /// <summary>
    /// Gets the properties of the JSON payload that are not declared on <see cref="Error"/>.
    /// </summary>
    /// <remarks>
    /// Like <see cref="Error.Metadata"/>, the error keeps its own read-only copy of the dictionary it is given, and
    /// the dictionary a reader gets back cannot be changed. Each value is cloned with <see cref="JsonElement.Clone"/>,
    /// so disposing the <see cref="JsonDocument"/> a value came from does not affect the error.
    /// </remarks>
    [JsonExtensionData]
    public IReadOnlyDictionary<string, JsonElement>? AdditionalProperties
    {
        get => _additionalProperties;
        init => _additionalProperties = _reading ? value : ErrorDictionaries.JsonProperties(value);
    }

    // System.Text.Json assigns a new dictionary to the extension data and fills it afterwards through the getter,
    // so while it reads, the dictionary is kept as assigned and becomes a read-only copy in OnDeserialized.
    private IReadOnlyDictionary<string, JsonElement>? _additionalProperties;
    private bool _reading;

    [SetsRequiredMembers]
    private UnrecognizedError(UnrecognizedError original) : base(original) =>
        _additionalProperties = ErrorDictionaries.JsonProperties(original._additionalProperties);

    void IJsonOnDeserializing.OnDeserializing() => _reading = true;

    void IJsonOnDeserialized.OnDeserialized()
    {
        _reading = false;
        _additionalProperties = ErrorDictionaries.JsonProperties(_additionalProperties);
    }
}
