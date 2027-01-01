using System.Globalization;

namespace TodoApp.WebApi;

/// <summary>The one 429 response, whichever limit refused the request.</summary>
public static class RateLimitRejection
{
    public static Task WriteAsync(HttpContext http, TimeSpan retryAfter, CancellationToken cancellationToken)
    {
        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;

        // Rounded up: rounding down invites a retry while the caller is still blocked.
        http.Response.Headers.RetryAfter =
            ((long)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        http.Response.ContentType = "application/problem+json";

        return http.Response.WriteAsync(
            """{"title":"Too many requests.","status":429,"detail":"Rate limit exceeded. Try again shortly."}""",
            cancellationToken);
    }
}
