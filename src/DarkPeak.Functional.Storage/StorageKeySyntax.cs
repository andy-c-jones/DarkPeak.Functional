using System.Globalization;
using System.Text;

namespace DarkPeak.Functional.Storage;

/// <summary>
/// The rules that decide whether a string is a portable storage key or prefix. They check syntax only: anything that
/// depends on a particular store (a base prefix, an Azure segment count, a local path length) is checked by that store
/// when the key is used.
/// </summary>
internal static class StorageKeySyntax
{
    internal const int MaxUtf8Bytes = 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly string[] ReservedDeviceNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    ];

    /// <summary>
    /// Returns a description of the first rule the value breaks, or <c>null</c> when it is a valid key.
    /// </summary>
    internal static string? Validate(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "must not be empty";
        }

        int byteCount;
        try
        {
            byteCount = StrictUtf8.GetByteCount(value);
        }
        catch (EncoderFallbackException)
        {
            return "contains invalid UTF-16 (an unpaired surrogate)";
        }

        if (byteCount > MaxUtf8Bytes)
        {
            return $"is {byteCount} UTF-8 bytes long; the portable limit is {MaxUtf8Bytes}";
        }

        if (!IsNormalized(value))
        {
            return "must be in Unicode Normalization Form C";
        }

        var start = 0;
        while (true)
        {
            var slash = value.IndexOf('/', start);
            var segment = slash < 0 ? value.AsSpan(start) : value.AsSpan(start, slash - start);
            var problem = ValidateSegment(segment);
            if (problem is not null)
            {
                return problem;
            }

            if (slash < 0)
            {
                return null;
            }

            start = slash + 1;
        }
    }

    private static string? ValidateSegment(ReadOnlySpan<char> segment)
    {
        if (segment.IsEmpty)
        {
            return "has an empty segment (a leading, trailing or doubled '/')";
        }

        if (segment is "." or "..")
        {
            return "has a '.' or '..' segment";
        }

        foreach (var c in segment)
        {
            if (char.IsControl(c))
            {
                return "contains a control character";
            }

            if (c is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
            {
                return $"contains '{c}', which is not portable";
            }
        }

        if (segment[^1] is '.' or ' ')
        {
            return "has a segment ending in '.' or a space";
        }

        var dot = segment.IndexOf('.');
        var stem = (dot < 0 ? segment : segment[..dot]).TrimEnd(' ');
        foreach (var reserved in ReservedDeviceNames)
        {
            if (stem.Equals(reserved, StringComparison.OrdinalIgnoreCase))
            {
                return $"has a segment named '{reserved}', a reserved device name on Windows";
            }
        }

        return null;
    }

    private static bool IsNormalized(string value)
    {
        foreach (var c in value)
        {
            if (c > 0x7F)
            {
                return value.IsNormalized(NormalizationForm.FormC);
            }
        }

        return true;
    }

    internal static ValidationError ToError(string subject, string problem) =>
        new()
        {
            Message = $"The {subject} is not valid: it {problem}.",
            Code = StorageErrors.InvalidKeyCode,
            Errors = new Dictionary<string, string[]>(StringComparer.Ordinal) { [subject] = [problem] },
        };
}
