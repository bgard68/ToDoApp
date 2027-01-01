using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TodoApp.Application.Auth.Commands.Login;
using TodoApp.Application.Auth.Commands.Register;
using TodoApp.Application.Common.Interfaces;
using TodoApp.WebApi;
using Xunit;

namespace TodoApp.IntegrationTests;

/// <summary>
/// The hourly cap on password hashing: what it refuses, what it must leave alone, and that the
/// delay it quotes is the real one.
/// </summary>
public class PasswordWorkBudgetTests
{
    private const int Budget = 3;
    private const string Caller = "198.51.100.9";

    [Fact]
    public async Task Signing_in_is_refused_once_the_hour_is_spent_even_for_unknown_emails()
    {
        using var factory = new BudgetFactory();
        var client = factory.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < Budget + 2; i++)
        {
            var response = await PostAsync(client, "login", $"nobody-{i}@example.test", "WrongPassword1");
            statuses.Add(response.StatusCode);
        }

        statuses.Should().Equal(
            HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized,
            HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData("login", "register")]
    [InlineData("register", "login")]
    public async Task Every_endpoint_that_hashes_draws_on_the_same_budget(string spentOn, string thenTried)
    {
        using var factory = new BudgetFactory();
        var client = factory.CreateClient();
        await SpendAsync(client, spentOn);

        var response = await PostAsync(client, thenTried);

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public void The_handlers_that_hash_are_the_ones_behind_budgeted_endpoints()
    {
        var hashing = typeof(LoginCommandHandler).Assembly.GetTypes()
            .Where(type => type.GetConstructors().Any(constructor =>
                constructor.GetParameters().Any(p => p.ParameterType == typeof(IPasswordHasher))));

        hashing.Should().BeEquivalentTo(
            [typeof(LoginCommandHandler), typeof(RegisterCommandHandler)],
            "a new handler that hashes needs SpendsPasswordWorkBudget() on its endpoint, and then adding here");
    }

    [Fact]
    public async Task The_refusal_is_the_usual_429_and_quotes_the_time_actually_left()
    {
        using var factory = new BudgetFactory();
        var client = factory.CreateClient();
        await SpendAsync(client, "login");
        factory.Clock.Advance(TimeSpan.FromMinutes(45) + TimeSpan.FromMilliseconds(500));

        var refused = await PostAsync(client, "login");

        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        refused.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        (await refused.Content.ReadAsStringAsync()).Should().Contain("\"status\":429");

        // 14 minutes 59.5 seconds remain, rounded up so the caller is not invited back too soon.
        refused.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromMinutes(15));

        factory.Clock.Advance(refused.Headers.RetryAfter.Delta!.Value);
        (await PostAsync(client, "login")).StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a caller who waits exactly as long as it was told must be let in");
    }

    [Fact]
    public async Task A_request_the_minute_limit_refuses_does_not_use_up_the_hour()
    {
        const int perMinute = Budget - 1;
        using var factory = new BudgetFactory(perMinute);
        var client = factory.CreateClient();
        for (var i = 0; i < Budget * 3; i++)
        {
            var response = await PostAsync(client, "login");
            response.StatusCode.Should().Be(
                i < perMinute ? HttpStatusCode.BadRequest : HttpStatusCode.TooManyRequests);
        }

        // Asked directly, as the same caller: only the requests let through were charged.
        var budget = factory.Services.GetRequiredService<PasswordWorkBudget>();
        var sameCaller = new DefaultHttpContext();
        sameCaller.Request.Headers["X-Forwarded-For"] = Caller;

        budget.TrySpend(sameCaller).Should().BeNull("one attempt of the hour is still unspent");
        budget.TrySpend(sameCaller).Should().NotBeNull("and it was the last one");
    }

    [Fact]
    public async Task One_caller_spending_its_budget_does_not_lock_anyone_else_out()
    {
        using var factory = new BudgetFactory();
        var client = factory.CreateClient();
        await SpendAsync(client, "login");

        var other = await PostAsync(client, "login", caller: "198.51.100.10");

        other.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Auth_endpoints_that_hash_nothing_keep_working()
    {
        using var factory = new BudgetFactory();
        var client = factory.CreateClient();
        await SpendAsync(client, "login");

        // Someone already signed in must not lose the session because sign-in is exhausted.
        var refresh = await PostAsync(client, "refresh");

        refresh.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_deployment_that_configures_nothing_gets_sixty_an_hour()
    {
        using var factory = new ProductionWebApplicationFactory();
        var client = factory.CreateClient();

        for (var i = 0; i < 60; i++)
        {
            (await PostAsync(client, "login")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        var refused = await PostAsync(client, "login");

        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        refused.Headers.RetryAfter!.Delta.Should().BeCloseTo(TimeSpan.FromHours(1), TimeSpan.FromMinutes(5));
    }

    [Theory]
    [InlineData(0, 3600)]
    [InlineData(60, 0)]
    public void A_setting_that_would_disable_the_cap_stops_startup(int permitLimit, int windowSeconds)
    {
        var create = () => new PasswordWorkBudget(
            new RateLimitOptions(permitLimit, windowSeconds), trustForwardedFor: false, TimeProvider.System);

        create.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*RateLimiting:Password*");
    }

    private static async Task SpendAsync(HttpClient client, string endpoint)
    {
        for (var i = 0; i < Budget; i++)
        {
            (await PostAsync(client, endpoint)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
    }

    /// <summary>Blank credentials by default: refused by validation, so nothing is really hashed.</summary>
    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient client, string endpoint, string email = "", string password = "", string caller = Caller)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/auth/{endpoint}")
        {
            Content = JsonContent.Create(new { email, password })
        };
        request.Headers.Add("X-Forwarded-For", caller);
        return await client.SendAsync(request);
    }

    private sealed class BudgetFactory(int perMinute = 10000) : CustomWebApplicationFactory
    {
        public ManualClock Clock { get; } = new();

        protected override IEnumerable<KeyValuePair<string, string?>> TestConfiguration =>
        [
            .. base.TestConfiguration,
            new("RateLimiting:Auth:PermitLimit", perMinute.ToString()),
            new("RateLimiting:TrustForwardedFor", "true"),
        ];

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services => services.AddSingleton(
                new PasswordWorkBudget(new RateLimitOptions(Budget, 3600), trustForwardedFor: true, Clock)));
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
