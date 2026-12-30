using System.Diagnostics.CodeAnalysis;

namespace DarkPeak.Functional;

/// <summary>
/// A result-like type that can be created from an error and can report the error it holds without its
/// success type being known.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Result{T, TError}"/> implements this interface, so generic code can be written for every
/// <c>Result&lt;T, Error&gt;</c> without knowing <c>T</c>. Constrain a type parameter to
/// <c>IFailable&lt;TResponse, Error&gt;</c> and it is satisfied only by <c>Result&lt;T, Error&gt;</c>: the
/// constraint needs no cast and no reflection. This is how the Mediator behaviors in
/// <c>DarkPeak.Functional.Mediator</c> can be registered once as open generics and still apply only to the
/// messages that return a result.
/// </para>
/// <para>
/// The members are implemented explicitly on <see cref="Result{T, TError}"/>, so they are reached through the
/// interface or a type parameter constrained to it, and do not add to the public surface of the result itself.
/// </para>
/// </remarks>
/// <typeparam name="TSelf">The implementing type.</typeparam>
/// <typeparam name="TError">The type of the error, must inherit from <see cref="Error"/>.</typeparam>
public interface IFailable<TSelf, TError>
    where TSelf : IFailable<TSelf, TError>
    where TError : Error
{
    /// <summary>
    /// Creates a failed instance that holds the error.
    /// </summary>
    /// <param name="error">The error.</param>
    /// <returns>A failed <typeparamref name="TSelf"/>.</returns>
    static abstract TSelf Fail(TError error);

    /// <summary>
    /// Gets the error when this instance is a failure. Never throws.
    /// </summary>
    /// <param name="error">The error when this instance is a failure, otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when this instance is a failure; otherwise <see langword="false"/>.</returns>
    bool TryGetError([MaybeNullWhen(false)] out TError error);
}
