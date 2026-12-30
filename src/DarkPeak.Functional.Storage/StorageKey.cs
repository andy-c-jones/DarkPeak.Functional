namespace DarkPeak.Functional.Storage;

/// <summary>
/// The key of one object: a <c>/</c>-separated path such as <c>reports/2026/summary.json</c>. Parsing validates the
/// syntax that is safe on every provider and common file system; it does not apply limits that depend on a particular
/// store, which that store checks when the key is used.
/// </summary>
/// <remarks>
/// <para>
/// A key is 1 to 1,024 UTF-8 bytes long, in Unicode Normalization Form C. Its segments are never empty (no leading,
/// trailing or doubled <c>/</c>) and never <c>.</c> or <c>..</c>; contain no control character and none of
/// <c>\ : * ? " &lt; &gt; |</c>; do not end in <c>.</c> or a space; and are not a Windows reserved device name such as
/// <c>CON</c> or <c>NUL</c>, with or without an extension.
/// </para>
/// <para>
/// Case is neither normalized nor detected. Keys that differ only by case are distinct on Azure Blob Storage and
/// Amazon S3 and the same name on a case-insensitive file system, so do not use case alone to tell keys apart.
/// </para>
/// <para>
/// Do not store a key that is a whole-segment prefix of another key (<c>a</c> and <c>a/b</c>). A local file system
/// cannot hold both and refuses with a <see cref="ConflictError"/>; flat Blob accounts and S3 accept both.
/// </para>
/// </remarks>
public sealed record StorageKey
{
    private StorageKey(string value)
    {
        Value = value;
    }

    /// <summary>
    /// Gets the key as a <c>/</c>-separated string.
    /// </summary>
    public string Value { get; }

    /// <summary>
    /// Gets the key's segments.
    /// </summary>
    public IReadOnlyList<string> Segments => Value.Split('/');

    /// <summary>
    /// Validates the syntax of <paramref name="value"/> and returns the key.
    /// </summary>
    /// <param name="value">The key text.</param>
    /// <returns>The key, or a <see cref="ValidationError"/> (code <c>invalid_key</c>) saying which rule it breaks.</returns>
    public static Result<StorageKey, Error> Parse(string? value)
    {
        var problem = StorageKeySyntax.Validate(value);
        return problem is null
            ? Result.Success<StorageKey, Error>(new StorageKey(value!))
            : Result.Failure<StorageKey, Error>(StorageKeySyntax.ToError("storage key", problem));
    }

    /// <summary>
    /// Returns <see cref="Value"/>.
    /// </summary>
    public override string ToString() => Value;
}
