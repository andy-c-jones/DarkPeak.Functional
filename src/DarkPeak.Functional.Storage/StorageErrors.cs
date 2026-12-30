namespace DarkPeak.Functional.Storage;

/// <summary>
/// Builders for the errors a store returns, so every provider reports the same outcome the same way. Provider codes
/// go in <see cref="Error.Code"/>.
/// </summary>
public static class StorageErrors
{
    /// <summary>Code of the <see cref="ValidationError"/> for a key or prefix that breaks the syntax.</summary>
    public const string InvalidKeyCode = "invalid_key";

    /// <summary>Code of the <see cref="ValidationError"/> for a key that is valid but too long for a particular store.</summary>
    public const string KeyBudgetExceededCode = "key_budget_exceeded";

    /// <summary>Code of the <see cref="ValidationError"/> for a source that produced a different length than declared.</summary>
    public const string ContentLengthMismatchCode = "content_length_mismatch";

    /// <summary>Code of the <see cref="ValidationError"/> for a listed provider key the syntax cannot represent.</summary>
    public const string UnrepresentableKeyCode = "unrepresentable_key";

    /// <summary>Code of the <see cref="StorageError"/> for a create-only write on a store that cannot make it atomic.</summary>
    public const string CreateOnlyUnsupportedCode = "create_only_unsupported";

    /// <summary>The <c>ResourceType</c> of the <see cref="NotFoundError"/> for a missing object.</summary>
    public const string ObjectResourceType = "object";

    /// <summary>
    /// A missing root directory, container or bucket. It is a configuration error, not an empty store.
    /// </summary>
    /// <param name="scopeType"><c>root</c>, <c>container</c> or <c>bucket</c>.</param>
    /// <param name="scopeName">The name of the scope, if it is safe to report.</param>
    /// <param name="providerCode">The provider's own error code, if any.</param>
    public static NotFoundError ScopeNotFound(string scopeType, string? scopeName = null, string? providerCode = null) =>
        new()
        {
            Message = scopeName is null ? $"The storage {scopeType} does not exist." : $"The storage {scopeType} '{scopeName}' does not exist.",
            Code = providerCode,
            ResourceType = scopeType,
            ResourceId = scopeName,
        };

    /// <summary>
    /// A key that holds no object.
    /// </summary>
    /// <param name="key">The missing key.</param>
    /// <param name="providerCode">The provider's own error code, if any.</param>
    public static NotFoundError ObjectNotFound(StorageKey key, string? providerCode = null) =>
        new()
        {
            Message = $"No object is stored under '{key}'.",
            Code = providerCode,
            ResourceType = ObjectResourceType,
            ResourceId = key.Value,
        };

    /// <summary>
    /// A create-only write onto a key that is taken, or any other clash with what is already stored.
    /// </summary>
    /// <param name="key">The key that clashes.</param>
    /// <param name="message">What clashed.</param>
    /// <param name="providerCode">The provider's own error code, if any.</param>
    public static ConflictError Conflict(StorageKey key, string? message = null, string? providerCode = null) =>
        new()
        {
            Message = message ?? $"An object is already stored under '{key}'.",
            Code = providerCode,
            ConflictingResource = key.Value,
        };

    /// <summary>
    /// An authenticated caller that is not allowed to do this.
    /// </summary>
    /// <param name="message">What was refused.</param>
    /// <param name="resource">The key or scope concerned, if it is safe to report.</param>
    /// <param name="providerCode">The provider's own error code, if any.</param>
    public static ForbiddenError Forbidden(string message, string? resource = null, string? providerCode = null) =>
        new() { Message = message, Code = providerCode, Resource = resource };

    /// <summary>
    /// Missing or failed authentication.
    /// </summary>
    /// <param name="message">What failed.</param>
    /// <param name="providerCode">The provider's own error code, if any.</param>
    public static UnauthorizedError Unauthorized(string message, string? providerCode = null) =>
        new() { Message = message, Code = providerCode, Reason = message };

    /// <summary>
    /// A provider timeout that is not the caller's own cancellation.
    /// </summary>
    /// <param name="message">What timed out.</param>
    /// <param name="timeout">The allowed duration, if known.</param>
    /// <param name="providerCode">The provider's own error code, if any.</param>
    public static TimeoutError Timeout(string message, TimeSpan? timeout = null, string? providerCode = null) =>
        new() { Message = message, Code = providerCode, Timeout = timeout };

    /// <summary>
    /// A key that parses but is too long for this store once its base prefix, segment count or path is counted.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="problem">The limit it breaks.</param>
    public static ValidationError KeyBudgetExceeded(StorageKey key, string problem) =>
        new()
        {
            Message = $"The storage key '{key}' is too long for this store: {problem}.",
            Code = KeyBudgetExceededCode,
            Errors = new Dictionary<string, string[]>(StringComparer.Ordinal) { ["storage key"] = [problem] },
        };

    /// <summary>
    /// A source that produced fewer or more bytes than the declared content length.
    /// </summary>
    /// <param name="declared">The declared length.</param>
    /// <param name="problem">What was observed.</param>
    public static ValidationError ContentLengthMismatch(long declared, string problem) =>
        new()
        {
            Message = $"The content did not match the declared length of {declared} bytes: {problem}.",
            Code = ContentLengthMismatchCode,
            Errors = new Dictionary<string, string[]>(StringComparer.Ordinal) { ["contentLength"] = [problem] },
        };

    /// <summary>
    /// A provider key that <see cref="StorageKey"/> cannot represent, found while listing.
    /// </summary>
    /// <param name="providerKey">The name as the provider reports it.</param>
    /// <param name="problem">The rule it breaks.</param>
    public static ValidationError UnrepresentableKey(string providerKey, string problem) =>
        new()
        {
            Message = $"The provider key '{providerKey}' cannot be used as a storage key: it {problem}.",
            Code = UnrepresentableKeyCode,
            Metadata = new Dictionary<string, object>(StringComparer.Ordinal) { ["providerKey"] = providerKey },
            Errors = new Dictionary<string, string[]>(StringComparer.Ordinal) { ["providerKey"] = [problem] },
        };

    /// <summary>
    /// A create-only write on a store whose file system or service cannot make it atomic. The write is refused rather
    /// than done as a check followed by an overwrite.
    /// </summary>
    /// <param name="provider">The provider name.</param>
    /// <param name="reason">Why create-only is not available.</param>
    public static StorageError CreateOnlyUnsupported(string provider, string reason) =>
        new()
        {
            Message = $"Create-only writes are not available: {reason}. Replace writes are unaffected.",
            Code = CreateOnlyUnsupportedCode,
            Provider = provider,
            IsTransient = false,
        };

    /// <summary>
    /// Anything else a provider reports.
    /// </summary>
    /// <param name="provider">The provider name.</param>
    /// <param name="message">What went wrong.</param>
    /// <param name="providerCode">The provider's own error code, if any.</param>
    /// <param name="statusCode">The HTTP status code, if any.</param>
    /// <param name="isTransient">Whether repeating the operation can succeed.</param>
    public static StorageError Other(
        string provider, string message, string? providerCode = null, int? statusCode = null, bool isTransient = false) =>
        new()
        {
            Message = message,
            Code = providerCode,
            Provider = provider,
            StatusCode = statusCode,
            IsTransient = isTransient,
        };
}
