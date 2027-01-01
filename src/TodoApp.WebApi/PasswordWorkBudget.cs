namespace TodoApp.WebApi;

/// <summary>
/// Caps how much password hashing one caller can cause over a long window, on top of the per-minute
/// <see cref="RateLimitPolicies.Auth"/> limit.
///
/// Every password attempt, including one for an email that does not exist, costs 600,000 PBKDF2
/// iterations. The minute limit alone still allows 14,400 of them a day from one address, which is
/// more CPU than a small hosting plan has.
///
/// The budget is per caller and never site-wide: a shared cap would let one person use it up and
/// lock everyone else out of signing in.
/// </summary>
/// <remarks>
/// Written here rather than built on <c>FixedWindowRateLimiter</c> because that limiter reports the
/// whole window as its retry delay however much of it has already passed. Over a minute that is a
/// small overstatement; over an hour it tells a caller to wait an hour when two minutes would do.
/// </remarks>
public sealed class PasswordWorkBudget
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Window> _windows = [];
    private readonly int _permitLimit;
    private readonly TimeSpan _length;
    private readonly bool _trustForwardedFor;
    private readonly TimeProvider _clock;
    private long _lastSweep;

    public PasswordWorkBudget(RateLimitOptions limit, bool trustForwardedFor, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(limit);
        ArgumentNullException.ThrowIfNull(clock);

        // A zero-length window would expire instantly and switch the cap off without a symptom.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit.PermitLimit, "RateLimiting:Password:PermitLimit");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit.WindowSeconds, "RateLimiting:Password:WindowSeconds");

        _permitLimit = limit.PermitLimit;
        _length = TimeSpan.FromSeconds(limit.WindowSeconds);
        _trustForwardedFor = trustForwardedFor;
        _clock = clock;
        _lastSweep = clock.GetTimestamp();
    }

    /// <summary>
    /// Spends one attempt from the caller's budget. Returns null when it was available, otherwise
    /// how long until the caller's window ends. A refused attempt does not extend the wait.
    /// </summary>
    public TimeSpan? TrySpend(HttpContext http)
    {
        var caller = ClientAddress.PartitionKey(http, _trustForwardedFor);

        lock (_lock)
        {
            var now = _clock.GetTimestamp();
            RemoveExpired(now);

            if (!_windows.TryGetValue(caller, out var window) ||
                _clock.GetElapsedTime(window.Start, now) >= _length)
            {
                window = new Window(now, 0);
            }

            if (window.Spent >= _permitLimit)
            {
                return _length - _clock.GetElapsedTime(window.Start, now);
            }

            _windows[caller] = window with { Spent = window.Spent + 1 };
            return null;
        }
    }

    /// <summary>Forgets callers whose window has ended, at most once per window.</summary>
    private void RemoveExpired(long now)
    {
        if (_clock.GetElapsedTime(_lastSweep, now) < _length)
        {
            return;
        }

        _lastSweep = now;
        foreach (var (caller, window) in _windows)
        {
            if (_clock.GetElapsedTime(window.Start, now) >= _length)
            {
                _windows.Remove(caller);
            }
        }
    }

    private readonly record struct Window(long Start, int Spent);
}

public static class PasswordWorkBudgetExtensions
{
    /// <summary>
    /// Charges this endpoint to the caller's <see cref="PasswordWorkBudget"/>. Put it on every
    /// endpoint that hashes a password.
    ///
    /// A filter rather than a second rate-limiting policy: an endpoint can only have one of those,
    /// and filters run after the rate-limiting middleware, so a request the minute limit refuses
    /// never gets here and costs nothing from the hour.
    /// </summary>
    public static RouteHandlerBuilder SpendsPasswordWorkBudget(this RouteHandlerBuilder endpoint) =>
        endpoint.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (http.RequestServices.GetRequiredService<PasswordWorkBudget>().TrySpend(http) is not { } retryAfter)
            {
                return await next(context);
            }

            await RateLimitRejection.WriteAsync(http, retryAfter, http.RequestAborted);
            return Results.Empty;
        });
}
