using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace TodoApp.IntegrationTests;

/// <summary>
/// The rate limits against a caller who forges <c>X-Forwarded-For</c>, through the real pipeline.
///
/// <see cref="ClientAddressTests"/> covers how the header is read. It cannot see that the framework
/// has its own reader, switched on by ASPNETCORE_FORWARDEDHEADERS_ENABLED, which runs first and
/// takes the proxy's entry off the header. Only a running host shows the two together.
/// </summary>
public class ForwardedHeaderRateLimitTests
{
    private const int PermitLimit = 5;

    public enum FrameworkSwitch { Absent, Off, On }

    [Theory]
    [InlineData(FrameworkSwitch.Absent)]
    [InlineData(FrameworkSwitch.Off)]
    [InlineData(FrameworkSwitch.On)]
    public async Task Varying_the_forged_part_of_the_header_does_not_buy_more_attempts(FrameworkSwitch framework)
    {
        using var factory = new ProxiedFactory(framework, trustForwardedFor: true);
        var client = factory.CreateClient();

        // What the app receives from a proxy that appended 198.51.100.9 to a header the caller wrote.
        var allowed = await CountAllowedAsync(client, i => $"9.9.9.{i}, 198.51.100.9");

        allowed.Should().Be(PermitLimit);
    }

    [Theory]
    [InlineData(FrameworkSwitch.Absent)]
    [InlineData(FrameworkSwitch.Off)]
    [InlineData(FrameworkSwitch.On)]
    public async Task Without_a_trusted_proxy_the_header_never_picks_the_partition(FrameworkSwitch framework)
    {
        using var factory = new ProxiedFactory(framework, trustForwardedFor: false);
        var client = factory.CreateClient();

        var allowed = await CountAllowedAsync(client, i => $"198.51.100.{i}");

        allowed.Should().Be(PermitLimit);
    }

    [Theory]
    [InlineData(FrameworkSwitch.Absent)]
    [InlineData(FrameworkSwitch.Off)]
    [InlineData(FrameworkSwitch.On)]
    public async Task Callers_behind_the_proxy_each_keep_their_own_allowance(FrameworkSwitch framework)
    {
        using var factory = new ProxiedFactory(framework, trustForwardedFor: true);
        var client = factory.CreateClient();
        await CountAllowedAsync(client, _ => "198.51.100.9");

        var allowed = await CountAllowedAsync(client, _ => "198.51.100.10");

        allowed.Should().Be(PermitLimit, "one caller running out must not lock out the next");
    }

    [Fact]
    public async Task An_IPv6_caller_cannot_rotate_addresses_inside_its_own_network()
    {
        using var factory = new ProxiedFactory(FrameworkSwitch.Absent, trustForwardedFor: true);
        var client = factory.CreateClient();

        var allowed = await CountAllowedAsync(client, i => $"[2001:db8:1:2::{i + 1:x}]:{50000 + i}");
        var neighbour = await CountAllowedAsync(client, _ => "[2001:db8:1:3::1]:50000");

        allowed.Should().Be(PermitLimit);
        neighbour.Should().Be(PermitLimit, "a different /64 is a different caller");
    }

    [Theory]
    [InlineData(FrameworkSwitch.On, HttpStatusCode.OK)]
    [InlineData(FrameworkSwitch.Absent, HttpStatusCode.TemporaryRedirect)]
    public async Task The_framework_switch_still_controls_the_forwarded_scheme(
        FrameworkSwitch framework, HttpStatusCode expected)
    {
        using var factory = new ProxiedFactory(framework, trustForwardedFor: true);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("X-Forwarded-For", "198.51.100.9");
        request.Headers.Add("X-Forwarded-Proto", "https");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(expected,
            "HTTPS redirection is skipped only when the forwarded scheme was believed");
    }

    /// <summary>
    /// Sends well over the limit and counts what got through. The password is blank, so a request
    /// that is let in ends as a 400 and the test pays for no hashing.
    /// </summary>
    private static async Task<int> CountAllowedAsync(HttpClient client, Func<int, string> forwardedFor)
    {
        var allowed = 0;
        for (var i = 0; i < PermitLimit * 3; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { email = "nobody@example.test", password = "" })
            };
            request.Headers.Add("X-Forwarded-For", forwardedFor(i));

            var response = await client.SendAsync(request);
            response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.TooManyRequests);
            allowed += response.StatusCode == HttpStatusCode.BadRequest ? 1 : 0;
        }

        return allowed;
    }

    private sealed class ProxiedFactory(FrameworkSwitch framework, bool trustForwardedFor)
        : CustomWebApplicationFactory
    {
        protected override IEnumerable<KeyValuePair<string, string?>> TestConfiguration =>
        [
            .. base.TestConfiguration,
            new("RateLimiting:Auth:PermitLimit", PermitLimit.ToString()),
            new("RateLimiting:TrustForwardedFor", trustForwardedFor.ToString()),
            new("https_port", "443"),
        ];

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Production, because that is where HTTPS redirection is on.
            builder.UseEnvironment(Environments.Production);
            base.ConfigureWebHost(builder);

            // The key ASPNETCORE_FORWARDEDHEADERS_ENABLED arrives as once the prefix is stripped.
            if (framework != FrameworkSwitch.Absent)
            {
                builder.UseSetting("ForwardedHeaders_Enabled", framework == FrameworkSwitch.On ? "true" : "false");
            }
        }
    }
}
