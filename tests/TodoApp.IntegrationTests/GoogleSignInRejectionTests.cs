using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Google.Apis.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using IHttpClientFactory = Google.Apis.Http.IHttpClientFactory;

namespace TodoApp.IntegrationTests;

/// <summary>
/// Malformed Google tokens through the real endpoint and the real validator. Each of these used to
/// escape the Google library as some parse exception and come back as a logged 500, which let an
/// anonymous caller fill the error log at will.
/// </summary>
public class GoogleSignInRejectionTests
{
    private const string ClientId = "client-id.apps.googleusercontent.com";

    public static TheoryData<string, string> MalformedTokens => new()
    {
        { "parts that are not base64", "a.b.c" },
        { "characters outside base64", "!!!.###.$$$" },
        { "nothing but separators", ".." },
        { "JSON null header", Token("null", "{}") },
        { "JSON null payload", Token("""{"alg":"RS256"}""", "null") },
        { "header that is not JSON", Token("hello", "{}") },
        { "payload that is not JSON", Token("""{"alg":"RS256"}""", "hello") },
        { "array payload", Token("""{"alg":"RS256"}""", "[1]") },
        { "text expiry", Token("""{"alg":"RS256"}""", """{"exp":"soon"}""") },
        { "expiry too big for an integer", Token("""{"alg":"RS256"}""", """{"exp":99999999999999999999999}""") },
        { "expiry too big for a date", Claims(expires: long.MaxValue) },
        { "issue time too small for a date", Claims(issued: long.MinValue) },
        { "deep nesting", Token("""{"alg":"RS256"}""", new string('[', 5_000)) },
        { "deep nesting over the length cap", Token("""{"alg":"RS256"}""", new string('[', 20_000)) },
        { "invalid UTF-8", $"{Encode([0xff, 0xfe, 0xfd])}.{Encode([0xff, 0xfe, 0xfd])}.AAAA" },
        { "signature that is not base64", $"{Encode("""{"alg":"RS256"}""")}.{Encode("{}")}.!!!" },
    };

    [Theory]
    [MemberData(nameof(MalformedTokens))]
    public async Task A_malformed_token_is_a_401_and_not_a_logged_error(string what, string idToken)
    {
        using var factory = new GoogleFactory(() => throw new HttpRequestException("keys unavailable"));

        var response = await SignInAsync(factory, idToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, what);
        factory.Errors.Should().BeEmpty(what);
    }

    [Fact]
    public async Task An_absurdly_long_token_is_refused_before_any_work_is_done_on_it()
    {
        var downloads = 0;
        using var factory = new GoogleFactory(() =>
        {
            Interlocked.Increment(ref downloads);
            throw new HttpRequestException("keys unavailable");
        });

        var response = await SignInAsync(factory, Claims() + new string('A', 20_000));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        downloads.Should().Be(0, "the library starts fetching Google's keys before it looks at the length");
    }

    [Fact]
    public async Task Failing_to_reach_Google_is_still_reported_as_a_fault()
    {
        using var factory = new GoogleFactory(() => throw new HttpRequestException("keys unavailable"));

        var response = await SignInAsync(factory, Claims());

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        factory.Errors.Should().ContainSingle().Which.Should().BeOfType<HttpRequestException>();
    }

    [Fact]
    public async Task Keys_that_do_not_parse_are_Googles_fault_and_not_the_tokens()
    {
        // The same exception type a malformed token causes, from the other side of the exchange.
        using var factory = new GoogleFactory(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>captive portal</html>")
        });

        var response = await SignInAsync(factory, Claims());

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        factory.Errors.Should().ContainSingle().Which.Should().BeAssignableTo<Newtonsoft.Json.JsonException>();
    }

    private static Task<HttpResponseMessage> SignInAsync(GoogleFactory factory, string idToken) =>
        factory.CreateClient().PostAsJsonAsync("/api/auth/google", new { idToken });

    /// <summary>A token that is right in every respect but its signature.</summary>
    private static string Claims(long? issued = null, long? expires = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Token(
            """{"alg":"RS256","typ":"JWT"}""",
            $$"""
            {"iss":"https://accounts.google.com","aud":"{{ClientId}}","sub":"1",
             "iat":{{issued ?? now - 60}},"exp":{{expires ?? now + 600}}}
            """);
    }

    private static string Token(string header, string payload) => $"{Encode(header)}.{Encode(payload)}.AAAA";

    private static string Encode(string text) => Encode(Encoding.UTF8.GetBytes(text));

    private static string Encode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// The app's own registration of the validator, with the download of Google's keys answered
    /// locally so that no test reaches the network, and every logged error kept.
    /// </summary>
    private sealed class GoogleFactory(Func<HttpResponseMessage> keys) : CustomWebApplicationFactory
    {
        private readonly ErrorLog _log = new();

        public IEnumerable<Exception?> Errors => _log.Errors;

        protected override IEnumerable<KeyValuePair<string, string?>> TestConfiguration =>
            [.. base.TestConfiguration, new("Authentication:Google:ClientId", ClientId)];

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IHttpClientFactory>(new StubKeys(keys));
                services.AddSingleton<ILoggerProvider>(_log);
            });
        }
    }

    private sealed class StubKeys(Func<HttpResponseMessage> respond) : HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => new Handler(respond);

        private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.Run(respond, cancellationToken);
        }
    }

    private sealed class ErrorLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<Exception?> Errors { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Errors.Enqueue(exception);
            }
        }

        public void Dispose()
        {
            // Nothing held: the errors stay readable after the host has gone.
        }
    }
}
