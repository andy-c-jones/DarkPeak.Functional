using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DarkPeak.Functional.DependencyInjection;

/// <summary>Registers named DarkPeak.Functional policies and memoized functions.</summary>
public static class DarkPeakFunctionalServiceCollectionExtensions
{
    /// <summary>Registers named policies from code-based settings.</summary>
    public static IServiceCollection AddDarkPeakFunctional(
        this IServiceCollection services,
        Action<DarkPeakFunctionalOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new DarkPeakFunctionalOptions();
        configure(options);
        return Register(services, options);
    }

    /// <summary>Registers named policies bound from configuration and validates them when the host starts.</summary>
    public static IServiceCollection AddDarkPeakFunctional(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = "DarkPeakFunctional")
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
        var options = new DarkPeakFunctionalOptions();
        configuration.GetSection(sectionName).Bind(options);
        return Register(services, options);
    }

    /// <summary>Registers a keyed singleton memoized asynchronous function.</summary>
    public static IServiceCollection AddMemoizedFunction<TKey, TValue>(
        this IServiceCollection services,
        string name,
        Func<IServiceProvider, Func<TKey, Task<TValue>>> function,
        Func<MemoizeOptions, MemoizeOptions>? configure = null)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(function);
        services.AddKeyedSingleton<Func<TKey, Task<TValue>>>(name, (provider, _) =>
            Memoize.FuncAsync(function(provider), options => ConfigureMemoize(options, name, configure)));
        return services;
    }

    /// <summary>Registers a keyed singleton memoized function with settings that resolve from the service provider.</summary>
    public static IServiceCollection AddMemoizedFunction<TKey, TValue>(
        this IServiceCollection services,
        string name,
        Func<IServiceProvider, Func<TKey, Task<TValue>>> function,
        Func<IServiceProvider, MemoizeOptions, MemoizeOptions> configure)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(configure);
        services.AddKeyedSingleton<Func<TKey, Task<TValue>>>(name, (provider, _) =>
            Memoize.FuncAsync(function(provider), options => ConfigureMemoize(provider, options, name, configure)));
        return services;
    }

    /// <summary>Registers a keyed singleton memoized asynchronous result function that caches successes only.</summary>
    public static IServiceCollection AddMemoizedResultFunction<TKey, TValue>(
        this IServiceCollection services,
        string name,
        Func<IServiceProvider, Func<TKey, Task<Result<TValue, Error>>>> function,
        Func<MemoizeOptions, MemoizeOptions>? configure = null)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(function);
        services.AddKeyedSingleton<Func<TKey, Task<Result<TValue, Error>>>>(name, (provider, _) =>
            MemoizeResult.FuncAsync(function(provider), options => ConfigureMemoize(options, name, configure)));
        return services;
    }

    /// <summary>Registers a keyed singleton memoized result function with settings resolved from the service provider.</summary>
    public static IServiceCollection AddMemoizedResultFunction<TKey, TValue>(
        this IServiceCollection services,
        string name,
        Func<IServiceProvider, Func<TKey, Task<Result<TValue, Error>>>> function,
        Func<IServiceProvider, MemoizeOptions, MemoizeOptions> configure)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(configure);
        services.AddKeyedSingleton<Func<TKey, Task<Result<TValue, Error>>>>(name, (provider, _) =>
            MemoizeResult.FuncAsync(function(provider), options => ConfigureMemoize(provider, options, name, configure)));
        return services;
    }

    /// <summary>Wraps the last unkeyed service registration with an explicit, typed decorator factory.</summary>
    public static IServiceCollection AddMemoizedDecorator<TService, TDecorator>(
        this IServiceCollection services,
        Func<IServiceProvider, TService, TDecorator> decorate)
        where TService : class
        where TDecorator : class, TService
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(decorate);
        var index = services
            .Select((descriptor, position) => (descriptor, position))
            .Where(item => !item.descriptor.IsKeyedService && item.descriptor.ServiceType == typeof(TService))
            .Select(item => (int?)item.position)
            .LastOrDefault();
        if (index is not { } registrationIndex)
            throw new InvalidOperationException($"Register {typeof(TService).Name} before adding a decorator.");

        var key = new object();
        var original = services[registrationIndex];
        services[registrationIndex] = AsKeyed(original, key);
        services.Add(ServiceDescriptor.Describe(
            typeof(TService),
            provider => decorate(provider, provider.GetRequiredKeyedService<TService>(key)),
            original.Lifetime));
        return services;
    }

    private static IServiceCollection Register(IServiceCollection services, DarkPeakFunctionalOptions settings)
    {
        services.AddOptions<DarkPeakFunctionalOptions>()
            .Configure(options => Copy(settings, options))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<DarkPeakFunctionalOptions>, DarkPeakFunctionalOptionsValidator>();
        services.AddSingleton<IHostedService, PolicyRegistryStartupCheck>();

        settings.RetryPolicies.Keys.ToList().ForEach(name =>
            services.AddKeyedSingleton<RetryPolicy>(name, (provider, _) => BuildRetry(provider, name)));
        settings.CircuitBreakers.Keys.ToList().ForEach(name =>
            services.AddKeyedSingleton<CircuitBreakerPolicy>(name, (provider, _) => BuildCircuitBreaker(provider, name)));
        settings.TimeoutPolicies.Keys.ToList().ForEach(name =>
            services.AddKeyedSingleton<TimeoutPolicy>(name, (provider, _) => BuildTimeout(provider, name)));
        settings.BulkheadPolicies.Keys.ToList().ForEach(name =>
            services.AddKeyedSingleton<BulkheadPolicy>(name, (provider, _) => BuildBulkhead(provider, name)));
        settings.RateLimitPolicies.Keys.ToList().ForEach(name =>
            services.AddKeyedSingleton<RateLimitPolicy>(name, (provider, _) => BuildRateLimit(provider, name)));
        settings.ResiliencePolicies.Keys.ToList().ForEach(name =>
            services.AddKeyedSingleton<ResiliencePolicy<Error>>(name, (provider, _) => BuildResilience(provider, name)));
        return services;
    }

    private static RetryPolicy BuildRetry(IServiceProvider provider, string name) =>
        BuildRetryOptions(provider, name).Build();

    private static RetryPolicyBuilder BuildRetryOptions(IServiceProvider provider, string name)
    {
        var options = provider.GetRequiredService<IOptions<DarkPeakFunctionalOptions>>().Value.RetryPolicies[name];
        var builder = new RetryPolicyBuilder().WithMaxAttempts(options.MaxAttempts)
            .WithBackoff(ToBackoff(options.Backoff));
        return options.PerAttemptTimeout is { } timeout ? builder.WithTimeout(timeout) : builder;
    }

    private static Func<int, TimeSpan> ToBackoff(BackoffPolicyOptions options) =>
        options.Strategy switch
        {
            BackoffStrategy.None => Backoff.None,
            BackoffStrategy.Constant => Backoff.Constant(options.InitialDelay),
            BackoffStrategy.Linear => Backoff.Linear(options.InitialDelay, options.Increment),
            BackoffStrategy.Exponential when options.MaxDelay is { } max =>
                Backoff.Exponential(options.InitialDelay, options.Multiplier, max),
            BackoffStrategy.Exponential => Backoff.Exponential(options.InitialDelay, options.Multiplier),
            _ => throw new InvalidOperationException($"Unsupported backoff strategy: {options.Strategy}.")
        };

    private static CircuitBreakerPolicy BuildCircuitBreaker(IServiceProvider provider, string name)
    {
        var options = provider.GetRequiredService<IOptions<DarkPeakFunctionalOptions>>().Value.CircuitBreakers[name];
        return CircuitBreaker.WithFailureThreshold(options.FailureThreshold).WithResetTimeout(options.ResetTimeout);
    }

    private static TimeoutPolicy BuildTimeout(IServiceProvider provider, string name)
    {
        var options = provider.GetRequiredService<IOptions<DarkPeakFunctionalOptions>>().Value.TimeoutPolicies[name];
        return TimeoutPolicy.Create().WithTimeout(options.Timeout);
    }

    private static BulkheadPolicy BuildBulkhead(IServiceProvider provider, string name)
    {
        var options = provider.GetRequiredService<IOptions<DarkPeakFunctionalOptions>>().Value.BulkheadPolicies[name];
        return Bulkhead.WithMaxConcurrency(options.MaxConcurrency).WithMaxQueueSize(options.MaxQueueSize);
    }

    private static RateLimitPolicy BuildRateLimit(IServiceProvider provider, string name)
    {
        var options = provider.GetRequiredService<IOptions<DarkPeakFunctionalOptions>>().Value.RateLimitPolicies[name];
        var builder = options.Strategy switch
        {
            RateLimitStrategy.FixedWindow => RateLimit.WithFixedWindow(options.PermitLimit, options.Window),
            RateLimitStrategy.SlidingWindow =>
                RateLimit.WithSlidingWindow(options.PermitLimit, options.Window, options.SegmentsPerWindow),
            RateLimitStrategy.TokenBucket =>
                RateLimit.WithTokenBucket(options.PermitLimit, options.TokensPerPeriod, options.Window),
            _ => throw new InvalidOperationException($"Unsupported rate-limit strategy: {options.Strategy}.")
        };
        return options.QueueLimit > 0
            ? builder.WithQueueing(options.QueueLimit, options.QueueTimeout).Build()
            : builder.Build();
    }

    private static ResiliencePolicy<Error> BuildResilience(IServiceProvider provider, string name)
    {
        var options = provider.GetRequiredService<IOptions<DarkPeakFunctionalOptions>>().Value;
        var setting = options.ResiliencePolicies[name];
        var builder = ResiliencePolicy.Create<Error>();
        if (setting.TimeoutPolicy is { } timeoutName)
            builder = builder.WithTimeout(provider.GetRequiredKeyedService<TimeoutPolicy>(timeoutName));
        if (setting.RetryPolicy is { } retryName)
            builder = builder.WithRetry(
                BuildRetryOptions(provider, retryName).Build(),
                options.RetryPolicies[retryName].PerAttemptTimeout is { } attemptTimeout
                    ? TimeoutPolicy.Create().WithTimeout(attemptTimeout)
                    : null);
        if (setting.RateLimitPolicy is { } rateName)
            builder = builder.WithRateLimit(provider.GetRequiredKeyedService<RateLimitPolicy>(rateName));
        if (setting.CircuitBreaker is { } breakerName)
            builder = builder.WithCircuitBreaker(provider.GetRequiredKeyedService<CircuitBreakerPolicy>(breakerName));
        if (setting.BulkheadPolicy is { } bulkheadName)
            builder = builder.WithBulkhead(provider.GetRequiredKeyedService<BulkheadPolicy>(bulkheadName));
        return builder.Build();
    }

    private static void Copy(DarkPeakFunctionalOptions source, DarkPeakFunctionalOptions target)
    {
        target.RetryPolicies = new(source.RetryPolicies, StringComparer.Ordinal);
        target.CircuitBreakers = new(source.CircuitBreakers, StringComparer.Ordinal);
        target.TimeoutPolicies = new(source.TimeoutPolicies, StringComparer.Ordinal);
        target.BulkheadPolicies = new(source.BulkheadPolicies, StringComparer.Ordinal);
        target.RateLimitPolicies = new(source.RateLimitPolicies, StringComparer.Ordinal);
        target.ResiliencePolicies = new(source.ResiliencePolicies, StringComparer.Ordinal);
    }

    private static MemoizeOptions ConfigureMemoize(
        MemoizeOptions options,
        string name,
        Func<MemoizeOptions, MemoizeOptions>? configure) =>
        (configure is null ? options : configure(options)).WithName(name);

    private static MemoizeOptions ConfigureMemoize(
        IServiceProvider provider,
        MemoizeOptions options,
        string name,
        Func<IServiceProvider, MemoizeOptions, MemoizeOptions> configure) =>
        configure(provider, options).WithName(name);

    private static ServiceDescriptor AsKeyed(ServiceDescriptor descriptor, object key) =>
        descriptor.ImplementationType is { } implementationType
            ? ServiceDescriptor.DescribeKeyed(descriptor.ServiceType, key, implementationType, descriptor.Lifetime)
            : descriptor.ImplementationFactory is { } implementationFactory
                ? ServiceDescriptor.DescribeKeyed(
                    descriptor.ServiceType,
                    key,
                    (provider, _) => implementationFactory(provider),
                    descriptor.Lifetime)
                : descriptor.ImplementationInstance is { } implementationInstance
                    ? ServiceDescriptor.KeyedSingleton(descriptor.ServiceType, key, implementationInstance)
                    : throw new InvalidOperationException($"The registration for {descriptor.ServiceType.Name} cannot be decorated.");
}
