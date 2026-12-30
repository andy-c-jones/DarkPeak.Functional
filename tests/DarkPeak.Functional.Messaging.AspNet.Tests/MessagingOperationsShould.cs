using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using DarkPeak.Functional.Messaging.AspNet;
using DarkPeak.Functional.Messaging.InMemory;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DarkPeak.Functional.Messaging.AspNet.Tests;

[MessageType("ping.received")]
public sealed record Ping(string Id);

[MessageType("ping.sent")]
public sealed record Pong(string Id);

// Ids starting with "bad" fail validation and are dead-lettered; Pong always is.
public sealed class PingHandler : IMessageHandler<Ping>
{
    public Task<Result<Unit, Error>> HandleAsync(Ping message, MessageContext context, CancellationToken cancellationToken) =>
        Task.FromResult(message.Id.StartsWith("bad", StringComparison.Ordinal)
            ? Result.Failure<Unit, Error>(new ValidationError { Message = "card 4111 1111 1111 1111 is invalid" })
            : Result.Success<Unit, Error>(Unit.Value));
}

public sealed class PongHandler : IMessageHandler<Pong>
{
    public Task<Result<Unit, Error>> HandleAsync(Pong message, MessageContext context, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Failure<Unit, Error>(new ValidationError { Message = "no" }));
}

public sealed class HeaderAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-User", out var user))
            return Task.FromResult(AuthenticateResult.NoResult());

        var claims = new List<Claim> { new(ClaimTypes.Name, user.ToString()) };
        if (Request.Headers.TryGetValue("X-Role", out var role))
            claims.Add(new Claim(ClaimTypes.Role, role.ToString()));

        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
    }
}

// A real Kestrel host on a free port, because the protection under test is the authorization middleware itself.
public sealed class MessagingOperationsShould
{
    private static async Task<WebApplication> StartAsync(
        Action<IServiceCollection>? services = null, Action<WebApplication>? map = null, string policy = "MessagingOps")
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, HeaderAuth>("test", null);
        builder.Services.AddAuthorization(options => options.AddPolicy("MessagingOps", p => p.RequireRole("ops")));
        builder.Services.AddDarkPeakMessaging(messaging => messaging
            .UseInMemory()
            .MapPublisher<Ping>("pings")
            .MapPublisher<Pong>("pings")
            .AddDeadLetterReplay()
            .AddConsumer(
                o => o with { Queue = "pings", Name = "pings", RedeliveryBackoff = _ => TimeSpan.FromMilliseconds(5), ShutdownGracePeriod = TimeSpan.FromSeconds(1) },
                routes => routes.Handle<Ping, PingHandler>().Handle<Pong, PongHandler>()));
        builder.Services.AddMessagingOperations(policy);
        services?.Invoke(builder.Services);

        var app = builder.Build();
        (map ?? (a => a.MapMessagingOperations("/ops")))(app);
        await app.StartAsync();
        return app;
    }

    private static async Task<(int Status, string Body)> CallAsync(
        WebApplication app, HttpMethod method, string path, string? user = null, string? role = null, string? json = null)
    {
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        using var request = new HttpRequestMessage(method, path);
        if (user is not null)
            request.Headers.Add("X-User", user);

        if (role is not null)
            request.Headers.Add("X-Role", role);

        if (json is not null)
            request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static Task<(int Status, string Body)> AsOps(WebApplication app, HttpMethod method, string path, string? json = null) =>
        CallAsync(app, method, path, "alice", "ops", json);

    private static async Task WaitForDeadLettersAsync(WebApplication app, int count)
    {
        var transport = app.Services.GetRequiredService<InMemoryTransport>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (transport.DeadLetterCount("pings") < count)
            await Task.Delay(10, timeout.Token);
    }

    [Test]
    public async Task Refuse_a_request_without_credentials_and_one_with_the_wrong_role()
    {
        await using var app = await StartAsync();

        var anonymous = await CallAsync(app, HttpMethod.Get, "/ops/consumers");
        var wrongRole = await CallAsync(app, HttpMethod.Get, "/ops/consumers", "mallory", "reader");

        await Assert.That(anonymous.Status).IsEqualTo(401);
        await Assert.That(wrongRole.Status).IsEqualTo(403);
    }

    [Test]
    public async Task List_the_consumers_with_their_queue_for_the_right_role()
    {
        await using var app = await StartAsync();

        var (status, body) = await AsOps(app, HttpMethod.Get, "/ops/consumers");
        using var json = JsonDocument.Parse(body);
        var consumer = json.RootElement[0];

        await Assert.That(status).IsEqualTo(200);
        await Assert.That(consumer.GetProperty("name").GetString()).IsEqualTo("pings");
        await Assert.That(consumer.GetProperty("queue").GetString()).IsEqualTo("pings");
        await Assert.That(consumer.GetProperty("pausedManually").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task Pause_and_resume_a_consumer_only_for_the_right_role()
    {
        await using var app = await StartAsync();
        var control = app.Services.GetRequiredService<IConsumerControl>();

        var refused = await CallAsync(app, HttpMethod.Post, "/ops/consumers/pings/pause");
        var stillRunning = control.Status("pings").GetValueOrThrow().PausedManually;
        var paused = await AsOps(app, HttpMethod.Post, "/ops/consumers/pings/pause");
        var nowPaused = control.Status("pings").GetValueOrThrow().PausedManually;
        var resumed = await AsOps(app, HttpMethod.Post, "/ops/consumers/pings/resume");
        var missing = await AsOps(app, HttpMethod.Post, "/ops/consumers/nope/pause");

        await Assert.That(refused.Status).IsEqualTo(401);
        await Assert.That(stillRunning).IsFalse();
        await Assert.That(paused.Status).IsEqualTo(200);
        await Assert.That(nowPaused).IsTrue();
        await Assert.That(resumed.Status).IsEqualTo(200);
        await Assert.That(missing.Status).IsEqualTo(404);
    }

    [Test]
    public async Task List_dead_letters_without_their_body_or_headers()
    {
        await using var app = await StartAsync();
        await app.Services.GetRequiredService<IMessagePublisher>().PublishAsync(new Ping("bad-1"));
        await WaitForDeadLettersAsync(app, 1);

        var refused = await CallAsync(app, HttpMethod.Get, "/ops/consumers/pings/dead-letters");
        var (status, body) = await AsOps(app, HttpMethod.Get, "/ops/consumers/pings/dead-letters");
        using var json = JsonDocument.Parse(body);
        var letter = json.RootElement[0];

        await Assert.That(refused.Status).IsEqualTo(401);
        await Assert.That(status).IsEqualTo(200);
        await Assert.That(letter.GetProperty("errorType").GetString()).IsEqualTo("ValidationError");
        await Assert.That(letter.GetProperty("bodyBytes").GetInt32()).IsGreaterThan(0);
        await Assert.That(letter.TryGetProperty("body", out _)).IsFalse();
        await Assert.That(letter.TryGetProperty("headers", out _)).IsFalse();
    }

    [Test]
    public async Task Replay_dead_letters_by_type_and_report_a_dry_run_without_changing_anything()
    {
        await using var app = await StartAsync();
        var publisher = app.Services.GetRequiredService<IMessagePublisher>();
        await publisher.PublishAsync(new Ping("bad-1"));
        await publisher.PublishAsync(new Pong("p1"));
        await WaitForDeadLettersAsync(app, 2);
        var transport = app.Services.GetRequiredService<InMemoryTransport>();

        var refused = await CallAsync(app, HttpMethod.Post, "/ops/consumers/pings/dead-letters/replay", json: "{}");
        var dry = await AsOps(app, HttpMethod.Post, "/ops/consumers/pings/dead-letters/replay", """{"dryRun":true}""");
        var afterDry = transport.DeadLetterCount("pings");
        var byType = await AsOps(app, HttpMethod.Post, "/ops/consumers/pings/dead-letters/replay", """{"type":"ping.sent","max":10}""");
        using var report = JsonDocument.Parse(byType.Body);

        await Assert.That(refused.Status).IsEqualTo(401);
        await Assert.That(dry.Status).IsEqualTo(200);
        await Assert.That(afterDry).IsEqualTo(2);
        await Assert.That(byType.Status).IsEqualTo(200);
        await Assert.That(report.RootElement.GetProperty("examined").GetInt32()).IsEqualTo(2);
        await Assert.That(report.RootElement.GetProperty("replayed").GetInt32()).IsEqualTo(1);
        await Assert.That(report.RootElement.GetProperty("skipped").GetInt32()).IsEqualTo(1);
    }

    [Test]
    public async Task Answer_not_found_for_the_dead_letters_of_a_consumer_that_does_not_exist()
    {
        await using var app = await StartAsync();

        var list = await AsOps(app, HttpMethod.Get, "/ops/consumers/nope/dead-letters");
        var replay = await AsOps(app, HttpMethod.Post, "/ops/consumers/nope/dead-letters/replay", "{}");

        await Assert.That(list.Status).IsEqualTo(404);
        await Assert.That(replay.Status).IsEqualTo(404);
    }

    private static async Task<string> TryStartAsync(Action<IServiceCollection>? services, Action<WebApplication>? map, string policy = "MessagingOps")
    {
        try
        {
            await using var app = await StartAsync(services, map, policy);
            return "started";
        }
        catch (Exception exception)
        {
            return exception.GetType().Name + ": " + exception.Message;
        }
    }

    [Test]
    public async Task Refuse_to_start_when_the_whole_group_was_made_anonymous()
    {
        var result = await TryStartAsync(null, app => app.MapMessagingOperations("/ops").AllowAnonymous());

        await Assert.That(result).Contains("anonymous");
    }

    [Test]
    public async Task Refuse_to_start_when_one_extra_endpoint_in_the_group_is_anonymous()
    {
        var result = await TryStartAsync(null, app => app.MapMessagingOperations("/ops").MapGet("/extra", () => "x").AllowAnonymous());

        await Assert.That(result).Contains("anonymous");
    }

    [Test]
    public async Task Refuse_to_start_when_the_policy_is_not_defined()
    {
        var result = await TryStartAsync(null, null, policy: "Undefined");

        await Assert.That(result).Contains("'Undefined'");
    }

    [Test]
    public async Task Refuse_to_start_when_the_endpoints_were_never_mapped()
    {
        var result = await TryStartAsync(null, _ => { });

        await Assert.That(result).Contains("MapMessagingOperations was not");
    }

    [Test]
    public async Task Refuse_to_map_the_endpoints_without_registering_them()
    {
        var app = WebApplication.CreateBuilder().Build();

        await Assert.That(() => app.MapMessagingOperations("/ops")).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Refuse_an_anonymous_endpoint_at_request_time_even_without_the_startup_check()
    {
        await using var app = await StartAsync(
            services => services.Remove(services.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType?.Name == "OperationsStartupCheck")),
            a => a.MapMessagingOperations("/ops").AllowAnonymous());

        var (status, _) = await CallAsync(app, HttpMethod.Get, "/ops/consumers");

        await Assert.That(status).IsEqualTo(500);
    }

    [Test]
    public async Task Have_no_overload_that_registers_the_endpoints_without_a_policy()
    {
        var overloads = typeof(MessagingOperationsExtensions).GetMethods().Where(m => m.Name == nameof(MessagingOperationsExtensions.AddMessagingOperations)).ToList();

        await Assert.That(overloads.Count).IsEqualTo(1);
        await Assert.That(overloads[0].GetParameters().Select(p => p.ParameterType)).IsEquivalentTo([typeof(IServiceCollection), typeof(string)]);
    }
}
