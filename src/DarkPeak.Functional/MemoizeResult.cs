namespace DarkPeak.Functional;

/// <summary>
/// Provides factory methods to create memoized versions of functions that return
/// <see cref="Result{T, TError}"/>, caching only successful results.
/// Failed results pass through uncached so subsequent calls retry the computation.
/// </summary>
/// <remarks>
/// <para>
/// Unlike <see cref="Memoize"/>, which caches any return value unconditionally,
/// <see cref="MemoizeResult"/> inspects the <see cref="Result{T, TError}"/> and only
/// stores the success value. This prevents caching transient failures — if a call fails,
/// the next call will re-execute the function instead of returning the cached failure.
/// </para>
/// <para>
/// This is particularly useful for HTTP calls, external service requests, and other operations
/// where failures are often transient and should be retried on the next attempt.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // Cache successful API responses for 5 minutes; failures are never cached
/// var cachedFetch = MemoizeResult.FuncAsync&lt;string, AppConfig, Error&gt;(
///     endpoint => httpClient.GetResultAsync&lt;AppConfig&gt;(endpoint),
///     opts => opts.WithExpiration(TimeSpan.FromMinutes(5)));
///
/// var result = await cachedFetch("/api/config");
/// // First call: fetches from API, caches on success
/// // Second call within 5 min: returns cached success immediately
/// // If first call failed: second call retries the API
/// </code>
/// </example>
public static class MemoizeResult
{
    /// <summary>
    /// Memoizes an async single-argument function that returns a <see cref="Result{T, TError}"/>,
    /// caching only successful results. Failed results are not cached.
    /// Concurrent calls for the same key share a single in-flight computation (thundering-herd protection).
    /// </summary>
    /// <typeparam name="TKey">The argument type (used as cache key).</typeparam>
    /// <typeparam name="TValue">The success value type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="func">The function to memoize.</param>
    /// <param name="configure">Optional configuration for TTL, max size, and distributed cache.</param>
    /// <returns>A memoized version of the function that caches only successful results.</returns>
    public static Func<TKey, Task<Result<TValue, TError>>> FuncAsync<TKey, TValue, TError>(
        Func<TKey, Task<Result<TValue, TError>>> func,
        Func<MemoizeOptions, MemoizeOptions>? configure = null)
        where TKey : notnull
        where TError : Error
    {
        var options = configure is null ? new MemoizeOptions() : configure(new MemoizeOptions());
        var cache = new MemoizeCache<TKey, TValue>(options);
        return cache.CreateAsync(func, Result.Success<TValue, TError>, SuccessValue);
    }

    /// <summary>
    /// Memoizes a synchronous single-argument function that returns a <see cref="Result{T, TError}"/>,
    /// caching only successful results. Failed results are not cached.
    /// Concurrent calls for the same key share a single in-flight computation.
    /// </summary>
    /// <typeparam name="TKey">The argument type (used as cache key).</typeparam>
    /// <typeparam name="TValue">The success value type.</typeparam>
    /// <typeparam name="TError">The error type.</typeparam>
    /// <param name="func">The function to memoize.</param>
    /// <param name="configure">Optional configuration for TTL, max size, and distributed cache.</param>
    /// <returns>A memoized version of the function that caches only successful results.</returns>
    public static Func<TKey, Result<TValue, TError>> Func<TKey, TValue, TError>(
        Func<TKey, Result<TValue, TError>> func,
        Func<MemoizeOptions, MemoizeOptions>? configure = null)
        where TKey : notnull
        where TError : Error
    {
        var options = configure is null ? new MemoizeOptions() : configure(new MemoizeOptions());
        var cache = new MemoizeCache<TKey, TValue>(options);
        return cache.CreateSync(func, Result.Success<TValue, TError>, SuccessValue);
    }

    private static (bool Cache, TValue Value) SuccessValue<TValue, TError>(Result<TValue, TError> result)
        where TError : Error =>
        result switch
        {
            Success<TValue, TError>(var value) => (true, value),
            Failure<TValue, TError> => (false, default!),
            null => throw new InvalidOperationException("The memoized function returned null instead of a result."),
        };
}
