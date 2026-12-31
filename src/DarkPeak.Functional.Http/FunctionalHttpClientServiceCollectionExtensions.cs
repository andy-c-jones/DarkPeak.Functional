using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Hosting;

namespace DarkPeak.Functional.Http;

/// <summary>Registers typed HttpClient instances that use named DarkPeak.Functional resilience policies.</summary>
public static class FunctionalHttpClientServiceCollectionExtensions
{
    /// <summary>Registers a typed client with optional named retry and circuit breaker policies.</summary>
    public static IHttpClientBuilder AddFunctionalHttpClient<TClient>(
        this IServiceCollection services,
        string? name = null,
        string? retryPolicyName = null,
        string? circuitBreakerName = null)
        where TClient : class =>
        services.AddHttpClient<TClient>(name ?? typeof(TClient).Name)
            .WithFunctionalResilience(retryPolicyName, circuitBreakerName);

    /// <summary>Registers an interface and typed implementation with optional named resilience policies.</summary>
    public static IHttpClientBuilder AddFunctionalHttpClient<TService, TImplementation>(
        this IServiceCollection services,
        string? name = null,
        string? retryPolicyName = null,
        string? circuitBreakerName = null)
        where TService : class
        where TImplementation : class, TService =>
        services.AddHttpClient<TService, TImplementation>(name ?? typeof(TService).Name)
            .WithFunctionalResilience(retryPolicyName, circuitBreakerName);

    /// <summary>Adds named retry and circuit breaker policies to an HttpClient handler pipeline.</summary>
    public static IHttpClientBuilder WithFunctionalResilience(
        this IHttpClientBuilder builder,
        string? retryPolicyName = null,
        string? circuitBreakerName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (retryPolicyName is null && circuitBreakerName is null)
            throw new ArgumentException("At least one named retry or circuit breaker policy is required.");
        if (retryPolicyName is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(retryPolicyName);
        if (circuitBreakerName is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(circuitBreakerName);

        builder.Services.AddSingleton<IHostedService>(services =>
            new FunctionalHttpPolicyStartupCheck(services, retryPolicyName, circuitBreakerName));
        return builder.AddHttpMessageHandler(services => new FunctionalResilienceHandler(
            retryPolicyName is { } retryName
                ? services.GetRequiredKeyedService<RetryPolicy>(retryName)
                : null,
            circuitBreakerName is { } breakerName
                ? services.GetRequiredKeyedService<CircuitBreakerPolicy>(breakerName)
                : null));
    }
}

internal sealed class FunctionalResilienceHandler(
    RetryPolicy? retry,
    CircuitBreakerPolicy? circuitBreaker) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        HttpResponseMessage? lastResponse = null;
        var retryPolicy = IsSafeToRetry(request) && retry is not null
            ? retry.WithRetryWhen(error => error is HttpRequestError or ExternalServiceError)
            : null;

        async Task<Result<HttpResponseMessage, Error>> Send(CancellationToken token)
        {
            lastResponse?.Dispose();
            lastResponse = null;
            try
            {
                var response = await base.SendAsync(
                    retryPolicy is null ? request : CloneRequest(request),
                    token);
                lastResponse = response;
                return (int)response.StatusCode >= (int)HttpStatusCode.InternalServerError
                    ? Result.Failure<HttpResponseMessage, Error>(new ExternalServiceError
                    {
                        Message = $"HTTP {(int)response.StatusCode} from the remote service."
                    })
                    : Result.Success<HttpResponseMessage, Error>(response);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException exception)
            {
                return Result.Failure<HttpResponseMessage, Error>(new HttpRequestError
                {
                    Message = exception.Message,
                    ExceptionType = exception.GetType().FullName
                });
            }
            catch (HttpRequestException exception)
            {
                return Result.Failure<HttpResponseMessage, Error>(new HttpRequestError
                {
                    Message = exception.Message,
                    ExceptionType = exception.GetType().FullName
                });
            }
        }

        Task<Result<HttpResponseMessage, Error>> ProtectedSend(CancellationToken token) =>
            circuitBreaker is null
                ? Send(token)
                : circuitBreaker.ExecuteAsync(Send, token);

        var result = retryPolicy is null
            ? await ProtectedSend(cancellationToken)
            : await retryPolicy.ExecuteAsync(ProtectedSend, cancellationToken);

        return result switch
        {
            Success<HttpResponseMessage, Error>(var response) => response,
            Failure<HttpResponseMessage, Error>(var error) when lastResponse is not null => lastResponse,
            Failure<HttpResponseMessage, Error>(var error) => throw new FunctionalHttpPolicyException(error),
            null => throw new InvalidOperationException("The HTTP resilience policy returned null instead of a result.")
        };
    }

    private static bool IsSafeToRetry(HttpRequestMessage request) =>
        request.Content is null
        && request.Method is { Method: "GET" or "HEAD" or "OPTIONS" };

    private static HttpRequestMessage CloneRequest(HttpRequestMessage request)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy
        };
        request.Headers.ToList().ForEach(header => clone.Headers.TryAddWithoutValidation(header.Key, header.Value));
        request.Options.ToList().ForEach(option =>
            clone.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value));
        return clone;
    }
}

internal sealed class FunctionalHttpPolicyException(Error error)
    : HttpRequestException(error.Message)
{
    internal Error Error { get; } = error;
}

internal sealed class FunctionalHttpPolicyStartupCheck(
    IServiceProvider services,
    string? retryPolicyName,
    string? circuitBreakerName) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (retryPolicyName is { } retryName)
            services.GetRequiredKeyedService<RetryPolicy>(retryName);
        if (circuitBreakerName is { } breakerName)
            services.GetRequiredKeyedService<CircuitBreakerPolicy>(breakerName);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
