namespace DarkPeak.Functional.Storage;

/// <summary>
/// A whole-segment prefix that selects a group of keys, such as <c>reports/</c>, or <see cref="Root"/> for all of
/// them. Segment alignment means <c>reports</c> never matches <c>reports-old/x</c>.
/// </summary>
public sealed record StoragePrefix
{
    private StoragePrefix(string value)
    {
        Value = value;
    }

    /// <summary>
    /// Gets the prefix that matches every key.
    /// </summary>
    public static StoragePrefix Root { get; } = new(string.Empty);

    /// <summary>
    /// Gets the prefix as text: empty for <see cref="Root"/>, otherwise segments followed by a trailing <c>/</c>.
    /// </summary>
    public string Value { get; }

    /// <summary>
    /// Gets a value saying whether this is <see cref="Root"/>.
    /// </summary>
    public bool IsRoot => Value.Length == 0;

    /// <summary>
    /// Validates <paramref name="value"/> as a prefix. <c>null</c> and the empty string mean <see cref="Root"/>; a
    /// single trailing <c>/</c> is accepted and normalized (<c>reports</c> and <c>reports/</c> are the same prefix).
    /// </summary>
    /// <param name="value">The prefix text.</param>
    /// <returns>The prefix, or a <see cref="ValidationError"/> (code <c>invalid_key</c>) saying which rule it breaks.</returns>
    public static Result<StoragePrefix, Error> Parse(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return Result.Success<StoragePrefix, Error>(Root);
        }

        var trimmed = value[^1] == '/' ? value[..^1] : value;
        var problem = StorageKeySyntax.Validate(trimmed);
        return problem is null
            ? Result.Success<StoragePrefix, Error>(new StoragePrefix(trimmed + "/"))
            : Result.Failure<StoragePrefix, Error>(StorageKeySyntax.ToError("storage prefix", problem));
    }

    /// <summary>
    /// Returns whether <paramref name="key"/> lies under this prefix.
    /// </summary>
    /// <param name="key">The key to test.</param>
    public bool Contains(StorageKey key) => key.Value.StartsWith(Value, StringComparison.Ordinal);

    /// <summary>
    /// Returns <see cref="Value"/>.
    /// </summary>
    public override string ToString() => Value;
}
