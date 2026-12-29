using System.Collections.Concurrent;
using Elarion.Abstractions;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Protection;
using Elarion.Mail;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Protection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Mail;

public sealed class MailFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) { }
}

public sealed class MailSqliteFixture : SqliteStoreFixture {
    protected override void AddStore(IServiceCollection services) { }
}

/// <summary>What a test sets up before its host is built.</summary>
internal sealed class MailTestSetup {
    public bool IsRelay { get; init; }
    public bool Protects { get; init; } = true;
    public Dictionary<string, string?> Settings { get; } = [];
    public Action<IServiceCollection>? Services { get; set; }
}

/// <summary>A host that sends mails to a stand-in, whose messages a test runs, on the test's clock.</summary>
internal sealed class MailTestHost(StoreHostView host, IAsyncDisposable owner, FakeTimeProvider clock, MailServiceStandIn service, LogLines log)
    : IAsyncDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public FakeTimeProvider Clock => clock;
    public MailServiceStandIn Service => service;
    public StoreHostView Host => host;
    public DateTimeOffset Now => clock.GetUtcNow();
    public IReadOnlyList<MailUndelivered> Undelivered => [.. host.Services.GetRequiredService<RecordedEvents>().All.OfType<MailUndelivered>()];
    public IReadOnlyList<MailComplained> Complaints => [.. host.Services.GetRequiredService<RecordedEvents>().All.OfType<MailComplained>()];
    public IReadOnlyList<string?> EventTenants => host.Services.GetRequiredService<RecordedEvents>().Tenants;
    public IEnumerable<string> Warnings => log.All.Where(static line => line.Level == LogLevel.Warning).Select(static line => line.Text);
    public IEnumerable<string> Log => log.All.Select(static line => line.Text);

    /// <summary>The registrations of a host whose mail service is a stand-in.</summary>
    public static (Action<IServiceCollection> Configure, FakeTimeProvider Clock, MailServiceStandIn Service, LogLines Log) Plan(MailTestSetup setup) {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 2, 8, 0, 0, TimeSpan.Zero));
        var service = new MailServiceStandIn(clock, setup.IsRelay);
        var log = new LogLines();
        var settings = new Dictionary<string, string?> {
            ["Elarion:Mail:Service"] = setup.IsRelay ? "Relay" : "Resend", ["Elarion:Mail:ApiKey"] = MailServiceStandIn.ApiKey,
            ["Elarion:Mail:BaseAddress"] = setup.IsRelay ? "https://relay.example/mail/" : null,
            ["Elarion:Mail:From"] = setup.IsRelay ? null : "Acme <billing@acme.example>"
        };
        foreach (var (key, value) in setup.Settings) settings["Elarion:Mail:" + key] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return (services => {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(configuration);
            services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(log));
            services.AddSingleton<RecordedEvents>();
            services.AddScoped<IIntegrationEventBus, RecordingBus>();
            services.AddElarionQueues(configure: static options => options.RunWorker = false);
            if (setup.Protects) services.AddSingleton<IColumnProtector>(ProtectionTestKeys.Ephemeral());
            services.AddElarionMail(configuration);
            services.AddHttpClient(MailOptions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => service);
            setup.Services?.Invoke(services);
        }, clock, service, log);
    }

    public async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work) {
        await using var scope = host.CreateScope();
        return await work(scope.Services);
    }

    public Task<Result<EnqueuedMail>> EnqueueAsync(OutgoingMail mail, MailSendOptions? options = null) {
        return InScopeAsync(services => services.GetRequiredService<IMailer>().EnqueueAsync(mail, options, Ct).AsTask());
    }

    public async Task<Guid> SendAsync(OutgoingMail? mail = null, MailSendOptions? options = null) {
        var result = await EnqueueAsync(mail ?? Invoice(), options);
        Assert.True(result.IsSuccess, result.IsSuccess ? null : result.Error.Message);
        return result.Value.Id;
    }

    /// <summary>Runs what is due, of the queue as the worker would.</summary>
    public async Task<IReadOnlyList<QueueCallReport>> RunAsync() {
        return await host.Services.GetRequiredService<IQueueTestSupport>()
            .RunDueAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), 1000, Ct);
    }

    /// <summary>Moves the clock in steps, and runs what is due after each.</summary>
    public async Task PassAsync(TimeSpan time, TimeSpan? step = null) {
        for (var passed = TimeSpan.Zero; passed < time; passed += step ?? time) {
            clock.Advance(step ?? time);
            await RunAsync();
        }
    }

    public async Task<MailInfo> InfoAsync(Guid id) {
        return Assert.Single(await InScopeAsync(services => services.GetRequiredService<IMailer>().FindAsync([id], Ct).AsTask()));
    }

    public async Task<MailState> StateAsync(Guid id) {
        return (await InfoAsync(id)).State;
    }

    public Task<MailRow?> RowAsync(Guid id) {
        return InScopeAsync(services => services.GetRequiredService<MailRecords>().ReadAsync(id, Ct));
    }

    public Task<List<MailFileRow>> FilesAsync(Guid id) {
        return InScopeAsync(services => services.GetRequiredService<MailRecords>().ReadFilesAsync(id, Ct));
    }

#pragma warning disable ELSQL042 // A statement of the tests, not of a user.
    public Task<long> CountAsync(string sql) {
        return InScopeAsync(services => services.GetRequiredService<ISqlSession>().QueryValueAsync<long>($"{SqlStatement.Verbatim(sql)}", Ct))!;
    }
#pragma warning restore ELSQL042

    public MailUpkeep Upkeep => host.Services.GetRequiredService<MailUpkeep>();

    public static OutgoingMail Invoice(string number = "17") {
        return new OutgoingMail {
            To = "ada@example.com", Subject = $"Invoice {number}", Text = $"Dear Ada, here is invoice {number}.",
            Attachments = [new ElarionFile("%PDF-1.7"u8.ToArray(), "application/pdf") { FileName = $"invoice-{number}.pdf" }]
        };
    }

    public static OutgoingMail ResetLink() {
        return new OutgoingMail {
            To = "ada@example.com", Subject = "Set a new password", Text = "https://acme.example/reset?code=s3cr3t-l1nk", Confidential = true
        };
    }

    public ValueTask DisposeAsync() {
        return owner.DisposeAsync();
    }
}

/// <summary>Everything a host logged, of every category.</summary>
internal sealed class LogLines : ILoggerProvider {
    private readonly ConcurrentQueue<(LogLevel Level, string Text)> _lines = new();

    public IReadOnlyList<(LogLevel Level, string Text)> All => [.. _lines];

    public ILogger CreateLogger(string categoryName) {
        return new Lines(this);
    }

    public void Dispose() { }

    private sealed class Lines(LogLines log) : ILogger {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
            log._lines.Enqueue((logLevel, formatter(state, exception) + exception));
        }
    }
}

/// <summary>The events that were published and committed.</summary>
internal sealed class RecordedEvents {
    private readonly ConcurrentQueue<(IIntegrationEvent Event, string? Tenant)> _events = new();

    public IReadOnlyList<IIntegrationEvent> All => [.. _events.Select(static item => item.Event)];

    /// <summary>The tenant each was published in.</summary>
    public IReadOnlyList<string?> Tenants => [.. _events.Select(static item => item.Tenant)];

    public void Add(IIntegrationEvent published, string? tenant) {
        _events.Enqueue((published, tenant));
    }
}

internal sealed class RecordingBus(RecordedEvents events, ISqlSession session, IServiceProvider services) : IIntegrationEventBus {
    public ValueTask PublishAsync<TEvent>(TEvent @event, CancellationToken ct = default) where TEvent : IIntegrationEvent {
        // In the transaction that ends the mail, or the event could be lost with a crash between the two.
        Assert.NotNull(session.CurrentTransaction);
        events.Add(@event, services.GetService<ITenantContext>()?.TenantId);
        return ValueTask.CompletedTask;
    }
}
