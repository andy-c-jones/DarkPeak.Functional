namespace DarkPeak.Functional.Storage;

/// <summary>
/// Thrown by the stream of an <see cref="ObjectContent"/> when a read fails after the object was opened. A
/// <c>Result</c> cannot describe that, because the open already succeeded.
/// <see cref="ObjectStoreExtensions.ReadAsync{T}"/> turns it back into a failed <c>Result</c>. Caller cancellation is
/// never wrapped: it surfaces as <see cref="OperationCanceledException"/>.
/// </summary>
public sealed class StorageStreamException : IOException
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="error">The mapped storage error.</param>
    /// <param name="innerException">The provider's exception, if any.</param>
    public StorageStreamException(StorageError error, Exception? innerException = null)
        : base((error ?? throw new ArgumentNullException(nameof(error))).Message, innerException)
    {
        Error = error;
    }

    /// <summary>
    /// Gets the mapped storage error.
    /// </summary>
    public StorageError Error { get; }
}
