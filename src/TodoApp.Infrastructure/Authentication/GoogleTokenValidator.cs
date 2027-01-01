using System.Text;
using Google.Apis.Auth;
using Google.Apis.Json;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using TodoApp.Application.Common.Interfaces;
using TodoApp.Application.Common.Models;
using IHttpClientFactory = Google.Apis.Http.IHttpClientFactory;

namespace TodoApp.Infrastructure.Authentication;

/// <summary>
/// Validates Google ID tokens using Google's published signing keys. Confirms the
/// signature, expiry, issuer, and that the audience matches our configured client ID.
/// </summary>
public class GoogleTokenValidator : IGoogleTokenValidator
{
    /// <summary>
    /// Longest token looked at. It is the library's own limit, but the library only applies it after
    /// decoding and parsing the whole thing.
    /// </summary>
    private const int MaxTokenLength = 10_000;

    private readonly GoogleAuthSettings _settings;
    private readonly IHttpClientFactory? _httpClientFactory;

    /// <summary>Creates a validator for the configured Google client ID.</summary>
    /// <param name="options">Google sign-in settings.</param>
    /// <param name="httpClientFactory">
    /// What downloads Google's signing keys. Nothing registers one, so the library uses its own;
    /// tests register one to keep the suite off the network and to simulate an outage.
    /// </param>
    public GoogleTokenValidator(
        IOptions<GoogleAuthSettings> options, IHttpClientFactory? httpClientFactory = null)
    {
        _settings = options.Value;
        _httpClientFactory = httpClientFactory;
    }

    public async Task<GoogleUserInfo?> ValidateAsync(string idToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_settings.ClientId))
        {
            throw new InvalidOperationException(
                "Google sign-in is not configured. Set Authentication:Google:ClientId.");
        }

        if (!IsReadable(idToken))
        {
            return null;
        }

        try
        {
            var settings = new GoogleJsonWebSignature.ValidationSettings
            {
                Audience = new[] { _settings.ClientId },
                HttpClientFactory = _httpClientFactory
            };

            var payload = await GoogleJsonWebSignature.ValidateAsync(idToken, settings);

            return FromPayload(payload);
        }
        catch (InvalidJwtException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the library can take <paramref name="idToken"/> apart. It decodes the same way the
    /// library does, because the library lets its own parse failures escape as whatever exception
    /// they happened to be, and an anonymous caller could turn each one into a logged 500.
    ///
    /// Done as a separate step rather than by catching more around the library call: that call also
    /// downloads Google's keys, and a broken download throws the same exception types. Caught there,
    /// an outage would be reported to every user as an invalid token.
    /// </summary>
    private static bool IsReadable(string? idToken)
    {
        if (idToken is null || idToken.Length > MaxTokenLength)
        {
            return false;
        }

        var parts = idToken.Split('.');
        if (parts.Length != 3)
        {
            return false;
        }

        try
        {
            var header = NewtonsoftJsonSerializer.Instance.Deserialize<GoogleJsonWebSignature.Header>(
                Encoding.UTF8.GetString(DecodeBase64Url(parts[0])));
            var payload = NewtonsoftJsonSerializer.Instance.Deserialize<GoogleJsonWebSignature.Payload>(
                Encoding.UTF8.GetString(DecodeBase64Url(parts[1])));
            DecodeBase64Url(parts[2]);

            return header is not null
                && payload is not null
                && IsDate(payload.IssuedAtTimeSeconds)
                && IsDate(payload.ExpirationTimeSeconds);
        }
        catch (FormatException)
        {
            // A part is not base64url. That is the caller's malformed token, not a fault here, and
            // "not readable" is the whole answer.
            return false;
        }
        catch (JsonException)
        {
            // The header or payload is not JSON of the expected shape (wrong type, number out of
            // range, nested too deeply). Same reasoning.
            return false;
        }
    }

    /// <summary>
    /// False for a timestamp no date can represent, which the library would throw on. A missing one
    /// is left for the library, which refuses it properly.
    /// </summary>
    private static bool IsDate(long? unixSeconds) =>
        unixSeconds is null ||
        (unixSeconds >= DateTimeOffset.MinValue.ToUnixTimeSeconds() &&
         unixSeconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds());

    private static byte[] DecodeBase64Url(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String((base64.Length % 4) switch
        {
            2 => base64 + "==",
            3 => base64 + "=",
            _ => base64
        });
    }

    /// <summary>
    /// Maps an already-verified Google payload onto our own model. Split out from
    /// <see cref="ValidateAsync"/> so the mapping is testable without a Google-signed token —
    /// validation itself needs Google's live signing keys and cannot run offline.
    /// </summary>
    public static GoogleUserInfo FromPayload(GoogleJsonWebSignature.Payload payload) => new(
        payload.Subject,
        payload.Email,
        payload.EmailVerified,
        payload.Name);
}
