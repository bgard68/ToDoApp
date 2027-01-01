using System.Threading.RateLimiting;
using Azure.Identity;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.OpenApi.Models;
using TodoApp.Application;
using TodoApp.Application.Common.Interfaces;
using TodoApp.Infrastructure;
using TodoApp.Infrastructure.Authentication;
using TodoApp.Infrastructure.Persistence;
using TodoApp.WebApi;
using TodoApp.WebApi.Authentication;
using TodoApp.WebApi.Endpoints;

var builder = WebApplication.CreateBuilder(args);

// Optional Azure Key Vault configuration source.
// Opt in ONLY when a vault URI is configured. When KeyVault:Uri is unset (local dev, CI, tests,
// or any environment without a vault), this block is skipped entirely — no Azure call, no
// credential lookup, no startup delay — and configuration falls back to user-secrets / env vars /
// appsettings exactly as before. When it IS set (an app setting in Azure), the vault is added last
// so its secrets override the earlier providers, and Jwt:Key resolves from the vault automatically.
// No consuming code changes: AuthenticationSetup still just reads Jwt:Key, and its fail-fast guard
// catches the case where neither the vault nor any other source supplies the key.
//
// Authenticate with the App Service system-assigned managed identity directly via
// ManagedIdentityCredential — NOT DefaultAzureCredential. DefaultAzureCredential probes ~8
// credential sources in sequence (environment, workload identity, dev tooling, etc.); on App
// Service those probes can stall, and the stacked timeouts blow the container's ~230s startup
// limit, causing a hang rather than a clear error. ManagedIdentityCredential targets exactly the
// identity that exists in Azure, so it resolves fast and, if the vault is unreachable/denied,
// fails fast with a real exception instead of hanging. This block only runs when KeyVault:Uri is
// set (Azure), so local development — which leaves the URI unset — is unaffected.
var keyVaultUri = builder.Configuration["KeyVault:Uri"];
if (!string.IsNullOrWhiteSpace(keyVaultUri))
{
    builder.Configuration.AddAzureKeyVault(
        new Uri(keyVaultUri),
        new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned));
}

const string CorsPolicy = "FrontendPolicy";

// Rate limiting. The auth endpoints are anonymous and each login runs 600,000 PBKDF2 iterations, so
// without a limiter they are both a credential-stuffing surface and a cheap way to saturate the
// (Free tier, single instance) CPU — review finding H3. Limits are configurable so a deployment
// can tune them and tests can drive them.
var authLimit = builder.Configuration.GetSection("RateLimiting:Auth").Get<RateLimitOptions>() ?? new RateLimitOptions(10, 60);
var passwordLimit = builder.Configuration.GetSection("RateLimiting:Password").Get<RateLimitOptions>() ?? new RateLimitOptions(60, 3600);
var globalLimit = builder.Configuration.GetSection("RateLimiting:Global").Get<RateLimitOptions>() ?? new RateLimitOptions(200, 60);

// Behind a reverse proxy every request appears to come from the proxy, which would collapse all
// users into one partition and throttle everyone at once. Azure App Service APPENDS the observed
// client IP to X-Forwarded-For, so the LAST entry is the platform's assertion — but only trust it
// where such a proxy actually exists, otherwise a client can forge the header to dodge the limit.
var trustForwardedFor = builder.Configuration.GetValue<bool>("RateLimiting:TrustForwardedFor");

// The rules for reading that header live in ClientAddress, where tests can reach them. The
// hand-rolled version that used to sit here left the :port attached for IPv6 callers, which gave
// each connection its own partition and so no limit at all.
string ClientKey(HttpContext http) => ClientAddress.PartitionKey(http, trustForwardedFor);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy(RateLimitPolicies.Auth, http =>
        RateLimitPartition.GetFixedWindowLimiter(ClientKey(http), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = authLimit.PermitLimit,
            Window = TimeSpan.FromSeconds(authLimit.WindowSeconds),
            QueueLimit = 0
        }));

    // Backstop for everything else, so an authenticated caller can't hammer the API either.
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
        RateLimitPartition.GetFixedWindowLimiter(ClientKey(http), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = globalLimit.PermitLimit,
            Window = TimeSpan.FromSeconds(globalLimit.WindowSeconds),
            QueueLimit = 0
        }));

    options.OnRejected = async (context, cancellationToken) =>
    {
        // Ask the limiter that rejected: the global backstop has its own window, and quoting the
        // auth one would tell a well-behaved client to retry while it is still blocked.
        var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var metadata)
            ? metadata
            : TimeSpan.FromSeconds(authLimit.WindowSeconds);
        await RateLimitRejection.WriteAsync(context.HttpContext, retryAfter, cancellationToken);
    };
});

// The long-window cap on password hashing, applied to the endpoints that hash (see AuthEndpoints).
builder.Services.AddSingleton(new PasswordWorkBudget(passwordLimit, trustForwardedFor, TimeProvider.System));

// X-Forwarded-For has exactly one reader: ClientAddress. ASPNETCORE_FORWARDEDHEADERS_ENABLED=true
// adds the framework's own middleware ahead of everything here, and that middleware REMOVES the
// entry the proxy appended once it has read it. The last entry left is then text the caller wrote,
// so varying it bought a fresh rate-limit partition per request. Only that one flag is cleared;
// X-Forwarded-Proto handling stays as the framework set it up. PostConfigure, so this runs after
// the framework's own setup whatever the registration order.
builder.Services.PostConfigure<ForwardedHeadersOptions>(options =>
    options.ForwardedHeaders &= ~ForwardedHeaders.XForwardedFor);

var allowedOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>() ?? new[] { "http://localhost:5173" };

builder.Services.AddCors(options =>
{
    options.AddPolicy(CorsPolicy, policy =>
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod()
              // Required for the httpOnly refresh cookie to be sent on cross-site requests
              // (review finding H2). Safe because the origin list is an explicit allow-list —
              // AllowCredentials cannot be combined with a wildcard origin, and ASP.NET Core
              // throws at startup if anyone tries.
              .AllowCredentials());
});

// Application + Infrastructure layers (Clean Architecture composition root).
builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);

#if DEBUG
// Development-only: swap in a fake Google validator so the Google sign-in flow can be exercised
// end to end (including the create-user success path) without a real Google ID token — used by the
// smoke test and local demos. Guarded by the Development environment AND an explicit config flag
// AND, since review finding M7, the DEBUG compilation symbol — so the type this resolves is not
// even present in the Release build that ships.
if (builder.Environment.IsDevelopment() &&
    builder.Configuration.GetValue<bool>("Authentication:Google:UseFake"))
{
    builder.Services.AddSingleton<IGoogleTokenValidator, FakeGoogleTokenValidator>();
}
#endif

// Refresh-token delivery (review finding H2): httpOnly cookie by default, with an opt-in to
// also return it in the body for clients that have not migrated.
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));

// JWT authentication + authorization (with security-stamp revocation check).
builder.Services.AddJwtAuthentication(builder.Configuration);

// Consistent RFC 7807 error responses.
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

// OpenAPI / Swagger with bearer support.
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Paste the access token (without the 'Bearer ' prefix)."
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();

// Demo seeding is opt-in and never implicit (review finding H1). appsettings.json ships
// DemoUser=false for every environment; appsettings.Development.json turns it on for local work.
// A deployed instance that wants the demo account must set Seed__DemoUser and Seed__Password
// explicitly, and the password comes from configuration rather than a constant in the assembly.
var demoSeed = builder.Configuration.GetSection(DemoSeedOptions.SectionName).Get<DemoSeedOptions>()
    ?? new DemoSeedOptions();

// Create and seed the database on startup — but never let a cold/paused database (e.g. Azure
// SQL serverless waking from auto-pause) block the app from starting. If the DB is unreachable
// here, we log and carry on; the schema/seed is retried in the background until it succeeds, and
// requests ride out the wake-up via the connection factory's transient-retry policy.
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    var startupLogger = services.GetRequiredService<ILogger<Program>>();
    try
    {
        await DbInitializer.InitializeAsync(services, demoSeed);
    }
    catch (Exception ex)
    {
        startupLogger.LogWarning(ex,
            "Database initialization was deferred at startup (database may be resuming). " +
            "It will be retried in the background.");

        // Retry the initialization off the startup path so the app can start serving immediately.
        _ = Task.Run(async () =>
        {
            for (var attempt = 1; attempt <= 10; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(15));
                try
                {
                    using var retryScope = app.Services.CreateScope();
                    await DbInitializer.InitializeAsync(retryScope.ServiceProvider, demoSeed);
                    startupLogger.LogInformation("Database initialization completed on background attempt {Attempt}.", attempt);
                    break;
                }
                catch (Exception retryEx)
                {
                    startupLogger.LogWarning(retryEx, "Background database initialization attempt {Attempt} failed.", attempt);
                }
            }
        });
    }
}

// Once at startup: the throttling budgets are per-instance, so a tier able to run several of them
// silently multiplies every limit, with no symptom.
ScaleOutCheck.Inspect(
    Environment.GetEnvironmentVariable("WEBSITE_SKU"),
    warning => app.Services.GetRequiredService<ILogger<Program>>().LogWarning("{Message}", warning));

app.UseExceptionHandler();

// Baseline response headers on everything, including error responses (review finding H2).
app.UseSecurityHeaders();

if (!app.Environment.IsDevelopment())
{
    // App Service already sets httpsOnly, but the app should not depend on the host for this.
    app.UseHsts();
    app.UseHttpsRedirection();
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors(CorsPolicy);

app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();

app.MapAuthEndpoints();
app.MapCategoryEndpoints();
app.MapTodoEndpoints();

// Swagger is only mapped in development; elsewhere the redirect just produced a 404 (finding L13).
if (app.Environment.IsDevelopment())
{
    app.MapGet("/", () => Results.Redirect("/swagger"))
       .ExcludeFromDescription();
}
else
{
    // GET *and* HEAD: uptime monitors and platform probes default to HEAD, and a health
    // endpoint that answers 405 to the probe watching it cannot report bad news.
    app.MapMethods("/", new[] { "GET", "HEAD" }, () => Results.Ok(new { status = "ok" }))
       .ExcludeFromDescription();
}

app.Run();

// Exposed so WebApplicationFactory<Program> can host the app in integration tests.
public partial class Program { }
