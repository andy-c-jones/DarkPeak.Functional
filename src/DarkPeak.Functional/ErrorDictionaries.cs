using System.Collections;
using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace DarkPeak.Functional;

// Error.Metadata, ValidationError.Errors and UnrecognizedError.AdditionalProperties keep their own read-only copy
// of the dictionary they are given, so neither the caller's dictionary nor a collection handed to a reader can
// change an error that is shared. The copy keeps the source's key comparer when the source is a Dictionary.
// Metadata values are not cloned; JSON values are, so that disposing their JsonDocument cannot break the error.
internal static class ErrorDictionaries
{
    internal static IReadOnlyDictionary<string, object>? Metadata(IReadOnlyDictionary<string, object>? source) =>
        source switch
        {
            null => null,
            MetadataSnapshot snapshot => snapshot,
            _ => new MetadataSnapshot(Copy(source, static value => value)),
        };

    internal static IReadOnlyDictionary<string, string[]>? FieldErrors(IReadOnlyDictionary<string, string[]>? source) =>
        source switch
        {
            null => null,
            FieldErrorsSnapshot snapshot => snapshot,
            _ => new FieldErrorsSnapshot(Copy(source, CopyMessages)),
        };

    internal static IReadOnlyDictionary<string, JsonElement>? JsonProperties(IReadOnlyDictionary<string, JsonElement>? source) =>
        source switch
        {
            null => null,
            JsonPropertiesSnapshot snapshot => snapshot,
            _ => new JsonPropertiesSnapshot(Copy(source, Detach)),
        };

    private static Dictionary<string, TValue> Copy<TValue>(
        IReadOnlyDictionary<string, TValue> source, Func<TValue, TValue> copyValue)
    {
        var copy = new Dictionary<string, TValue>(source.Count, (source as Dictionary<string, TValue>)?.Comparer);
        foreach (var (key, value) in source)
            copy[key] = copyValue(value);

        return copy;
    }

    // Arrays cannot be made read-only, so field messages are copied on the way in and on every read.
    private static string[] CopyMessages(string[] messages) =>
        messages is null ? null! : (string[])messages.Clone();

    // Clone returns the element itself when its document is not disposable, as after deserialization.
    private static JsonElement Detach(JsonElement value) =>
        value.ValueKind == JsonValueKind.Undefined ? value : value.Clone();

    private sealed class MetadataSnapshot(Dictionary<string, object> entries)
        : ReadOnlyDictionary<string, object>(entries);

    // ReadOnlyDictionary and its key/value views expose the backing collection through ICollection.SyncRoot.
    private sealed class JsonPropertiesSnapshot(Dictionary<string, JsonElement> entries)
        : ReadOnlyDictionary<string, JsonElement>(entries.ToFrozenDictionary(entries.Comparer));

    private sealed class FieldErrorsSnapshot(Dictionary<string, string[]> entries)
        : IReadOnlyDictionary<string, string[]>
    {
        public string[] this[string key] => CopyMessages(entries[key]);

        public IEnumerable<string> Keys => entries.Keys;

        public IEnumerable<string[]> Values => entries.Values.Select(CopyMessages);

        public int Count => entries.Count;

        public bool ContainsKey(string key) => entries.ContainsKey(key);

        public bool TryGetValue(string key, [MaybeNullWhen(false)] out string[] value)
        {
            if (entries.TryGetValue(key, out var messages))
            {
                value = CopyMessages(messages);
                return true;
            }

            value = null;
            return false;
        }

        public IEnumerator<KeyValuePair<string, string[]>> GetEnumerator() =>
            entries.Select(entry => KeyValuePair.Create(entry.Key, CopyMessages(entry.Value))).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
