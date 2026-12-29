using System.Security.Claims;
using System.Text;
using Elarion.Abstractions.Hosting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Data.Sqlite;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Elarion.Benchmarks.WebApp;

/// <summary>
/// What every arm of the end-to-end web benchmark shares, so the arms differ only in the application layer: Kestrel on
/// loopback, no log provider, JWT bearer authentication, OpenTelemetry tracing and metrics without an exporter, and an
/// in-memory SQLite database.
/// </summary>
public static class BenchmarkInfrastructure {
    public const string Issuer = "elarion-benchmarks";
    public const string Audience = "elarion-benchmarks";
    public const string UserIdClaimType = "sub";
    public const string RoleClaimType = "role";
    public const string Role = "admin";

    // A fixed key: the benchmark's tokens are minted and validated in one process and protect nothing.
    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("elarion-benchmarks-signing-key-32b!"));

    /// <summary>
    /// Configures what an arm's host shares with the others. Logging keeps its default filter but loses its providers:
    /// where an application's logs go is the deployment's choice, and a console sink would measure the console.
    /// Telemetry is the OpenTelemetry SDK with the ASP.NET Core and Elarion sources and meters, every trace sampled, and
    /// no exporter, so the benchmark pays for recording and not for a collector.
    /// </summary>
    public static void ConfigureShared(WebApplicationBuilder builder, BenchmarkHostOptions options) {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        builder.WebHost.UseUrls(options.Urls);
        builder.Logging.ClearProviders();

        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(jwt => {
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters = new TokenValidationParameters {
                    ValidIssuer = Issuer,
                    ValidAudience = Audience,
                    IssuerSigningKey = SigningKey,
                    NameClaimType = UserIdClaimType,
                    RoleClaimType = RoleClaimType,
                };
            });
        builder.Services.AddAuthorization();

        if (options.Telemetry) {
            builder.Services.AddOpenTelemetry()
                .WithTracing(tracing => tracing
                    .SetSampler(new AlwaysOnSampler())
                    .AddSource("Elarion.*")
                    .AddAspNetCoreInstrumentation())
                .WithMetrics(metrics => metrics
                    .AddMeter("Elarion.*")
                    .AddAspNetCoreInstrumentation());
        }
    }

    /// <summary>A bearer token for a user in the <see cref="Role"/> role, valid for a day.</summary>
    public static string CreateToken() {
        var handler = new JsonWebTokenHandler();
        return handler.CreateToken(new SecurityTokenDescriptor {
            Issuer = Issuer,
            Audience = Audience,
            Expires = DateTime.UtcNow.AddDays(1),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
            Subject = new ClaimsIdentity([
                new Claim(UserIdClaimType, "benchmark-user"),
                new Claim(RoleClaimType, Role),
            ]),
        });
    }
}

/// <summary>
/// A SQLite database in memory, shared by every connection of the process that names it (<c>Mode=Memory;Cache=Shared</c>).
/// The database lives while one connection to it is open, so this holds one open for the host's lifetime. In memory the
/// benchmark measures the application and the provider, not the disk.
/// </summary>
public sealed class InMemorySqliteDatabase : IDisposable {
    private readonly SqliteConnection _keepAlive;

    public InMemorySqliteDatabase() {
        ConnectionString = new SqliteConnectionStringBuilder {
            // A name no other host of the process uses; ordering does not matter for it.
#pragma warning disable ELID001
            DataSource = "elarion-bench-" + Guid.NewGuid().ToString("N"),
#pragma warning restore ELID001
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
        }.ToString();
        _keepAlive = new SqliteConnection(ConnectionString);
        _keepAlive.Open();
    }

    public string ConnectionString { get; }

    public void Dispose() => _keepAlive.Dispose();
}

/// <summary>How an arm's host is started.</summary>
public sealed record BenchmarkHostOptions {
    /// <summary>The address Kestrel listens on; port 0 picks a free port.</summary>
    public string Urls { get; init; } = "http://127.0.0.1:0";

    /// <summary>Whether OpenTelemetry records traces and metrics (default: yes, as in a deployed application).</summary>
    public bool Telemetry { get; init; } = true;

    /// <summary>
    /// Names the PostgreSQL database of the Elarion host instead of SQLite in memory, for what only several nodes have. The
    /// benchmark gives it, so that this application, and the code generated for it, is the same on both.
    /// </summary>
    public Action<IElarionBuilder>? PostgreSql { get; init; }

    /// <summary>The command-line arguments handed to the host builder.</summary>
    public string[] Args { get; init; } = [];
}
