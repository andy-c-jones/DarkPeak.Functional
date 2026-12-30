using System.Text.Json;
using DarkPeak.Functional;
using DarkPeak.Functional.Extensions;
using DarkPeak.Functional.Redis;
using StackExchange.Redis;

namespace Examples.Redis;

public sealed record UserProfile(string Id, string DisplayName, string Email);

public interface IProfileSource
{
    Task<Result<UserProfile, Error>> FetchAsync(string id);

    Task<UserProfile> LoadAsync(string id);
}

public static class ProfileCaching
{
    public static RedisCacheProvider<string, UserProfile> CreateProvider(IDatabase database) =>
        new(database, keyPrefix: "profiles:", jsonOptions: new JsonSerializerOptions(JsonSerializerDefaults.Web));

    // L1 in-memory LRU in front of L2 Redis. The provider is typed on the success value, not on the Result.
    public static Func<string, Task<Result<UserProfile, Error>>> CachedFetch(
        IProfileSource source, RedisCacheProvider<string, UserProfile> provider) =>
        MemoizeResult.FuncAsync<string, UserProfile, Error>(
            source.FetchAsync,
            options => options
                .WithMaxSize(1_000)
                .WithExpiration(TimeSpan.FromMinutes(10))
                .WithCacheProvider(provider));

    // Without expiration or a max size, Redis is the only cache.
    public static Func<string, Task<Result<UserProfile, Error>>> RedisOnlyFetch(
        IProfileSource source, RedisCacheProvider<string, UserProfile> provider) =>
        MemoizeResult.FuncAsync<string, UserProfile, Error>(
            source.FetchAsync,
            options => options.WithCacheProvider(provider));

    // Plain Memoize caches whatever the function returns, so reserve it for functions that cannot fail.
    public static Func<string, Task<UserProfile>> CachedLoad(
        IProfileSource source, RedisCacheProvider<string, UserProfile> provider) =>
        Memoize.FuncAsync<string, UserProfile>(
            source.LoadAsync,
            options => options
                .WithExpiration(TimeSpan.FromMinutes(5))
                .WithCacheProvider(provider));
}

public static class ProfileLookups
{
    public static Task<string> DisplayNameAsync(ICacheProvider<string, UserProfile> cache, string id) =>
        cache.GetAsync(id).Match(profile => profile.DisplayName, () => "unknown");

    public static Task EvictAsync(ICacheProvider<string, UserProfile> cache, string id) =>
        cache.RemoveAsync(id);
}
