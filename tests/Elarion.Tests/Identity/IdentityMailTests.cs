using System.Net;
using System.Text;
using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.MultiTenancy;
using Elarion.EntityFrameworkCore.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Identity;

/// <summary>The mails of ASP.NET Core Identity go through <see cref="IMailer"/> (spec 0158, FR-055), here with Identity's own endpoints.</summary>
public sealed class IdentityMailTests {
    private const string Ada = """{"email":"ada@example.com","password":"Passw0rd!"}""";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
    private readonly List<SentMail> _mails = [];
    private readonly List<string> _log = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0158_FR055_TheMailsOfIdentitysEndpoints_AreConfidentialMailsOfTheMailer_InTheTenantOfTheRequest() {
        await using var app = await StartAsync(services => {
            services.AddScoped<IMailer>(provider => new Recorder(_mails, provider.GetRequiredService<ITenantContext>()));
            services.AddScoped<ITenantResolver, TenantOfTheHeader>();
            services.AddElarionTenantScoping();
        });
        using var client = ClientOf(app);

        await PostAsync(client, "/register", Ada);
        var confirm = Assert.Single(_mails);
        Assert.Equal(("ada@example.com", true, "acme"), (confirm.Mail.To, confirm.Mail.Confidential, confirm.Tenant));
        Assert.Contains("/confirmEmail?userId=", confirm.Mail.Html);
        // The link works for a day, and nobody needs the mail after that.
        Assert.Equal(_clock.GetUtcNow().AddDays(1), confirm.Options!.ExpiresAt);

        var link = WebUtility.HtmlDecode(confirm.Mail.Html!.Split('\'')[1]);
        (await client.GetAsync(link, Ct)).EnsureSuccessStatusCode();
        await PostAsync(client, "/forgotPassword", """{"email":"ada@example.com"}""");
        Assert.Equal(2, _mails.Count);
        Assert.True(_mails[1].Mail.Confidential);
    }

    [Fact]
    public async Task Spec0158_FR055_AnAddressThatIsNone_IsLogged_AndAnswersAsAnyOther() {
        await using var app = await StartAsync(services => services.AddScoped<IMailer>(_ => new Recorder(_mails, null) {
            Refuses = AppError.Validation("no", MailErrorCodes.InvalidRecipient)
        }));
        using var client = ClientOf(app);

        await PostAsync(client, "/register", Ada);

        Assert.Contains(_log, static line => line.Contains("no valid address"));
        Assert.DoesNotContain(_log, static line => line.Contains("ada@example.com"));
    }

    [Fact]
    public async Task Spec0158_FR055_AHostThatCannotSendThem_FailsAndSaysWhy() {
        await using var app = await StartAsync(services => services.AddScoped<IMailer>(_ => new Recorder(_mails, null) {
            Refuses = AppError.BusinessRule("The host protects no columns.", MailErrorCodes.NoProtection)
        }));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            app.Services.GetRequiredService<IEmailSender>().SendEmailAsync("ada@example.com", "Hello", "<p>Hello</p>"));

        Assert.Contains(MailErrorCodes.NoProtection, refused.Message);
    }

    // A package of its own sends them, so the host's modules need not (ADR-0306).
    [Fact]
    public void Spec0155_FR002_TheMailsOfIdentity_AreAUseOfTheMailer_ThatRefusesNoHost() {
        var services = new ServiceCollection();
        services.AddElarionIdentityMails();
        services.AddElarionIdentityMails();

        var use = Assert.Single(services, static service => service.ServiceType == typeof(ElarionCapabilityUse)).ImplementationInstance as ElarionCapabilityUse;
        Assert.Equal((ElarionCapability.Mail, false), (use!.Capability, use.IsRequired));
    }

    [Fact]
    public async Task Spec0158_FR055_WithoutAMailer_IdentityHasItsOwnSender_AndTheLogSaysThatNothingIsSent() {
        await using var app = await StartAsync();

        Assert.IsType<NoOpEmailSender>(app.Services.GetRequiredService<IEmailSender>());
        Assert.Single(_log, static line => line.Contains("Elarion.Mail"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Spec0158_FR055_ASenderOfTheApplication_Stays_AndIdentitysOwnOneThatSendsNothingDoesNot(bool ofTheApplication) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<IMailer>(_ => new Recorder(_mails, null));
        if (ofTheApplication) services.AddSingleton<IEmailSender, SenderOfTheApplication>();
        // A host that sets Identity up itself, in the order that has Identity's sender first.
        services.AddIdentityCore<ApplicationUser>().AddApiEndpoints();

        services.AddElarionIdentityMails();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        Assert.Equal(ofTheApplication, provider.GetRequiredService<IEmailSender>() is SenderOfTheApplication);
        Assert.IsNotType<NoOpEmailSender>(provider.GetRequiredService<IEmailSender>());
        Assert.Single(provider.GetServices<IEmailSender>());
    }

    private async Task<WebApplication> StartAsync(Action<IServiceCollection>? configure = null) {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders().AddProvider(new Lines(_log));
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        builder.Services.AddSingleton(_ => connection); // the database lives as long as the host
        builder.Services.AddDbContext<AccountsDbContext>((provider, options) => options.UseSqlite(provider.GetRequiredService<SqliteConnection>()));
        builder.Services.AddSingleton<TimeProvider>(_clock);
        builder.Services.AddElarionIdentity<ApplicationUser, ApplicationRole, AccountsDbContext>().AddApiEndpoints();
        builder.Services.AddAuthorization();
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        await using (var scope = app.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AccountsDbContext>().Database.EnsureCreatedAsync(Ct);
        app.UseAuthorization();
        app.MapIdentityApi<ApplicationUser>();
        await app.StartAsync(Ct);
        return app;
    }

    private static HttpClient ClientOf(WebApplication app) {
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var client = new HttpClient { BaseAddress = new Uri(address) };
        client.DefaultRequestHeaders.Add("X-Tenant", "acme");
        return client;
    }

    private static async Task PostAsync(HttpClient client, string path, string json) {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        (await client.PostAsync(path, content, Ct)).EnsureSuccessStatusCode();
    }

    private sealed record SentMail(OutgoingMail Mail, MailSendOptions? Options, string? Tenant);

    private sealed class Recorder(List<SentMail> mails, ITenantContext? tenant) : IMailer {
        public AppError? Refuses { get; init; }

        public ValueTask<Result<EnqueuedMail>> EnqueueAsync(OutgoingMail mail, MailSendOptions? options = null, CancellationToken ct = default) {
            if (Refuses is { } refused) return ValueTask.FromResult<Result<EnqueuedMail>>(refused);
            mails.Add(new SentMail(mail, options, tenant?.TenantId));
            return ValueTask.FromResult<Result<EnqueuedMail>>(new EnqueuedMail(Guid.CreateVersion7(), MailState.Waiting, EnqueuedMailOutcome.Added));
        }

        public ValueTask<IReadOnlyList<MailInfo>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) {
            throw new NotSupportedException();
        }

        public ValueTask<bool> CancelAsync(Guid id, CancellationToken ct = default) {
            throw new NotSupportedException();
        }
    }

    private sealed class TenantOfTheHeader(IHttpContextAccessor accessor, IServiceProvider services) : ITenantResolver {
        // The mail is stored in a scope of its own, which must not have to ask again.
        public string? Resolve() {
            return accessor.HttpContext?.RequestServices == services ? accessor.HttpContext.Request.Headers["X-Tenant"].ToString() : null;
        }
    }

    private sealed class SenderOfTheApplication : IEmailSender {
        public Task SendEmailAsync(string email, string subject, string htmlMessage) {
            return Task.CompletedTask;
        }
    }

    private sealed class Lines(List<string> lines) : ILoggerProvider, ILogger {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
            if (!IsEnabled(logLevel)) return;
            lock (lines) lines.Add(formatter(state, exception));
        }

        public void Dispose() {
        }
    }
}

public sealed class AccountsDbContext(DbContextOptions<AccountsDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.ApplyElarionIdentity<ApplicationUser, ApplicationRole, Guid>();
    }
}
