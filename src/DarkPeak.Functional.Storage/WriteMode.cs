namespace DarkPeak.Functional.Storage;

/// <summary>
/// Says what <see cref="IObjectStore.PutAsync"/> does when the key already holds an object. There is no default: the
/// caller has to choose.
/// </summary>
public enum WriteMode
{
    /// <summary>
    /// Store the object only if the key is free. If it is taken, the write fails with a
    /// <see cref="ConflictError"/> and the existing object is left untouched. Never replaces anything, on any
    /// provider: where a store cannot guarantee that, the write fails with a <see cref="StorageError"/> whose code is
    /// <see cref="StorageErrors.CreateOnlyUnsupportedCode"/> instead of falling back to check-then-overwrite.
    /// </summary>
    CreateOnly = 1,

    /// <summary>
    /// Store the object, replacing whatever the key holds. Snapshots and older versions that a provider keeps are
    /// never removed by a replace.
    /// </summary>
    Replace = 2,
}
