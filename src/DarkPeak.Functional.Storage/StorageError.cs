namespace DarkPeak.Functional.Storage;

/// <summary>
/// An error from a storage provider that has no more specific core error: a service outage, a throttled request, an
/// I/O failure on the local disk, or a create-only write that the provider cannot make atomic.
/// </summary>
/// <remarks>
/// The provider's own error code, when it has one, is in <see cref="Error.Code"/>. Portable outcomes use the core
/// errors instead (<see cref="NotFoundError"/>, <see cref="ConflictError"/>, <see cref="ForbiddenError"/>,
/// <see cref="UnauthorizedError"/>, <see cref="TimeoutError"/>, <see cref="ValidationError"/>), also with the
/// provider's code in <see cref="Error.Code"/>. Register the type for JSON with
/// <see cref="StorageJsonSerializerOptionsExtensions.AddStorageErrorTypes"/>.
/// </remarks>
public sealed record StorageError : Error
{
    /// <summary>
    /// Gets or sets the provider that produced the error: <c>local</c>, <c>azure-blob</c> or <c>s3</c>.
    /// </summary>
    public required string Provider { get; init; }

    /// <summary>
    /// Gets or sets the HTTP status code the service returned, when there was one.
    /// </summary>
    public int? StatusCode { get; init; }

    /// <summary>
    /// Gets or sets a value saying whether repeating the same operation can succeed: server errors, throttling,
    /// timeouts and I/O errors that pass. Only idempotent operations (reads, deletes, replaces of identical content)
    /// should be repeated.
    /// </summary>
    public bool IsTransient { get; init; }
}
