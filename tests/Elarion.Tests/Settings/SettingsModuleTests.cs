using Elarion.Sql.Tenancy;
using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Settings;
using Elarion.Auditing.PostgreSql;
using Elarion.Fields;
using Elarion.Hosting;
using Elarion.Settings;
using Elarion.Settings.Operations;
using Elarion.Settings.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Testing.Sql;
using Elarion.Tests.Authorization;
using Elarion.Tests.Hosting;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;
using SettingSets = Elarion.Settings.Operations.ElarionPermissionSets.Settings;

namespace Elarion.Tests.Settings;

/// <summary>
/// The module Settings (spec 0163) through the generated pipelines on PostgreSQL, so that the permission, the transaction and
/// the audit record are those of a host.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SettingsModuleTests(SettingsModuleFixture fixture) : IClassFixture<SettingsModuleFixture> {
    private const string Secret = "k3y-of-the-mail-provider";
    private const string NewSecret = "an-0ther-k3y-entirely";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Spec0163_FR003_TheModule_HasAPermissionPerOperation_AndTheSetsReadAndOperate() {
        var services = new ServiceCollection();
        SettingsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionAuthorization();
        using var provider = services.BuildServiceProvider();

        var module = provider.GetRequiredService<IPermissionCatalog>().Modules.Single();

        module.Module.Should().Be("Settings");
        module.Permissions.Select(static entry => entry.Permission).Should().BeEquivalentTo("settings.list", "settings.set", "settings.reset");
        SettingSets.Read.Should().Be("settings:read");
        SettingSets.Operate.Should().Be("settings:operate");
        module.PermissionSets.Single(static set => set.Id == SettingSets.Read).Permissions.Should().Equal(SettingsModule.List);
        module.PermissionSets.Single(static set => set.Id == SettingSets.Operate).Permissions
            .Should().BeEquivalentTo(SettingsModule.List, SettingsModule.Set, SettingsModule.Reset);
    }

    [Fact]
    public void Spec0163_FR004_FR024_EveryOperation_IsForPeopleAndMcp_AndAChangeIsAuditedWithoutNeedingATrail() {
        var handlers = typeof(SettingsModule).Assembly.GetTypes()
            .Where(static type => type.GetCustomAttribute<OperationAttribute>() is not null).ToArray();

        handlers.Should().HaveCount(3);
        foreach (var handler in handlers) {
            var operation = handler.GetCustomAttribute<OperationAttribute>()!;
            operation.Transports.Should().Be(OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp);
            var audited = handler.GetCustomAttribute<AuditableAttribute>();
            if (operation.Name == SettingsModule.List) audited.Should().BeNull();
            else audited.Should().BeEquivalentTo(new { Resource = "settings", RequiresTrail = false });
        }
    }

    [Fact]
    public async Task Spec0163_FR006_TheList_HoldsTheSettingsOfTheApplicationAndOfTheModulesThatAreOn_ByModuleAndKey() {
        await using var host = await HostAsync();

        var list = (await OkAsync<ListSettings, SettingList>(host, new ListSettings())).Settings;

        list.Select(static setting => (setting.Module, setting.Key)).Should().Equal(
            (null, "app:title"), ("Mail", "mail:apiKey"), ("Mail", "mail:footer"), ("Mail", "mail:retries"), ("Mail", "mail:sender"),
            ("Mail", "mail:smtp"));
        var retries = list.Single(static setting => setting.Key == "mail:retries");
        retries.Should().BeEquivalentTo(new {
            Description = "How often a mail is tried again.", Access = SettingAccess.Editable, Source = SettingSource.Default,
            HasValue = true, Version = 0, IsSecret = false, IsOutOfLimits = false, ConfigurationKey = (string?)null
        });
        retries.Value!.Value.GetInt32().Should().Be(5);
        retries.Field.Should().BeEquivalentTo(new { Kind = ValueFieldKind.Integer, IsRequired = true, Minimum = "0", Maximum = "20" });
        list.Single(static setting => setting.Key == "mail:smtp").Field.Members!.Select(static member => member.Name).Should().Equal("host", "port");
    }

    [Theory]
    [InlineData("RETR", "mail:retries")]
    [InlineData(" tried AGAIN ", "mail:retries")]
    [InlineData("title", "app:title")]
    [InlineData("nothing of the kind")]
    public async Task Spec0163_FR007_ASearch_LooksInTheKeyAndTheDescription(string search, params string[] keys) {
        await using var host = await HostAsync();

        (await OkAsync<ListSettings, SettingList>(host, new ListSettings { Search = search })).Settings
            .Select(static setting => setting.Key).Should().Equal(keys);
    }

    [Fact]
    public async Task Spec0163_FR016_FR017_FR024_AChange_IsInForce_AnswersTheSetting_AndLeavesOneRecord() {
        await using var host = await HostAsync();

        var set = await OkAsync<SetSetting, SettingInfo>(host, Set("mail:retries", "8"));
        set.Should().BeEquivalentTo(new { Source = SettingSource.Store, Version = 1 });
        set.Value!.Value.GetInt32().Should().Be(8);
        set.ChangedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        (await OkAsync<ListSettings, SettingList>(host, new ListSettings { Search = "retries" })).Settings.Single()
            .Should().BeEquivalentTo(set, static options => options.Excluding(static setting => setting.Value));

        var reset = await OkAsync<ResetSetting, SettingInfo>(host, new ResetSetting { Key = "mail:retries", Version = 1 });
        reset.Should().BeEquivalentTo(new { Source = SettingSource.Default, Version = 0, ChangedAt = (DateTimeOffset?)null });
        // Nothing is stored: a second reset changes nothing and is no conflict.
        await OkAsync<ResetSetting, SettingInfo>(host, new ResetSetting { Key = "mail:retries", Version = 0 });

        var records = await RecordsAsync(host);
        records.Select(static record => (record.Action, record.ResourceType, record.ResourceId, record.UserId)).Should().Equal(
            ("settings.set", "settings", "mail:retries", "op-1"), ("settings.reset", "settings", "mail:retries", "op-1"),
            ("settings.reset", "settings", "mail:retries", "op-1"));
        records.Select(static record => record.Changes).Should().SatisfyRespectively(
            static changes => changes.Should().Contain("\"oldValue\":\"5\"").And.Contain("\"newValue\":\"8\"").And.Contain("mail:retries"),
            static changes => changes.Should().Contain("\"oldValue\":\"8\"").And.Contain("\"newValue\":\"5\""),
            static changes => (changes ?? "[]").Should().Be("[]"));
    }

    [Fact]
    public async Task Spec0163_FR017_OfTwoPeopleWhoSawTheSameVersion_TheSecondIsRefused_AndTheFirstValueStays() {
        await using var host = await HostAsync();
        await OkAsync<SetSetting, SettingInfo>(host, Set("mail:retries", "8"));

        var second = await CallAsync<SetSetting, SettingInfo>(host, Set("mail:retries", "3"));
        var reset = await CallAsync<ResetSetting, SettingInfo>(host, new ResetSetting { Key = "mail:retries", Version = 0 });

        second.Error.Kind.Should().Be(ErrorKind.Conflict);
        second.Error.Code.Should().Be(SettingErrorCodes.ConcurrencyConflict);
        reset.Error.Code.Should().Be(SettingErrorCodes.ConcurrencyConflict);
        (await ReadAsync(host, "mail:retries")).Value!.Value.GetInt32().Should().Be(8);
    }

    [Fact]
    public async Task Spec0163_FR018_AValueThatBreaksALimit_IsRefusedAtTheMemberOfTheRequest_AndStoresNothing() {
        await using var host = await HostAsync();

        var number = await CallAsync<SetSetting, SettingInfo>(host, Set("mail:retries", "50"));
        var text = await CallAsync<SetSetting, SettingInfo>(host, Set("mail:retries", "\"many\""));
        var member = await CallAsync<SetSetting, SettingInfo>(host, Set("mail:smtp", """{"port":25}"""));

        number.Error.Kind.Should().Be(ErrorKind.Validation);
        number.Error.Code.Should().Be(SettingErrorCodes.InvalidValue);
        FieldsOf(number.Error)["value"].Single().Should().Contain("between 0 and 20");
        FieldsOf(text.Error).Keys.Should().Equal("value");
        FieldsOf(member.Error).Keys.Should().Equal("value.host");
        (await ReadAsync(host, "mail:retries")).Version.Should().Be(0);
        (await ReadAsync(host, "mail:smtp")).Version.Should().Be(0);
    }

    [Fact]
    public async Task Spec0163_FR008_FR011_FR020_FR021_WhatTheOperationsDoNotChange_IsSaidSo_AndRefused() {
        await using var host = await HostAsync(configuration: new Dictionary<string, string?> {
            ["mail:retries"] = "7", ["Mail:Footer"] = "From the deployment"
        });

        var pinned = await ReadAsync(host, "mail:retries");
        pinned.Should().BeEquivalentTo(new {
            Access = SettingAccess.Pinned, Source = SettingSource.Configuration, ConfigurationKey = "mail:retries", EnvironmentVariable = "mail__retries"
        });
        pinned.Value!.Value.GetInt32().Should().Be(7);
        (await ReadAsync(host, "mail:footer")).Should().BeEquivalentTo(new {
            Access = SettingAccess.Editable, Source = SettingSource.ConfigurationFallback, ConfigurationKey = "Mail:Footer",
            EnvironmentVariable = "Mail__Footer"
        });
        (await ReadAsync(host, "mail:sender")).Access.Should().Be(SettingAccess.ModuleOnly);

        foreach (var (key, value, code) in new[] {
                     ("mail:retries", "8", SettingErrorCodes.Pinned), ("mail:sender", "\"a@b.c\"", SettingsErrors.NotEditable),
                     ("ghost:mode", "1", SettingsErrors.NotFound), ("user:theme", "\"dark\"", SettingsErrors.NotFound),
                     ("no:such", "1", SettingsErrors.NotFound)
                 }) {
            (await CallAsync<SetSetting, SettingInfo>(host, Set(key, value))).Error.Code.Should().Be(code, key);
            (await CallAsync<ResetSetting, SettingInfo>(host, new ResetSetting { Key = key, Version = 0 })).Error.Code.Should().Be(code, key);
        }

        // The module's own operation, and code that reads a setting of a module that is switched off, go on.
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<ISettingsManager>();
        (await manager.SetAsync(ModuleSettings.Sender, "a@b.c", cancellationToken: Ct)).IsSuccess.Should().BeTrue();
        (await manager.GetAsync(ModuleSettings.Ghost, cancellationToken: Ct)).Should().Be(3);
    }

    // SC-002: nothing a person or an operator can read holds a secret, whatever happens to it.
    [Fact]
    public async Task Spec0163_SC002_FR009_FR010_FR025_ASecret_IsInNoAnswerRecordTraceOrLogLine() {
        var said = new ConcurrentQueue<string>();
        using var listener = new ActivityListener {
            ShouldListenTo = static _ => true, Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => said.Enqueue(string.Join(' ', activity.TagObjects.Select(static tag => $"{tag.Key}={tag.Value}")
                .Concat(activity.Events.SelectMany(static entry => entry.Tags.Select(static tag => $"{tag.Key}={tag.Value}")))))
        };
        ActivitySource.AddActivityListener(listener);
        await using var host = await HostAsync(customize: services => services.AddLogging(logging => logging
            .SetMinimumLevel(LogLevel.Trace).AddProvider(new Everything(said))));
        var key = Text(Secret);

        await SayAsync(await CallAsync<ListSettings, SettingList>(host, new ListSettings()));
        await SayAsync(await CallAsync<SetSetting, SettingInfo>(host, Set("mail:apiKey", key)));
        var set = await ReadAsync(host, "mail:apiKey");
        set.Should().BeEquivalentTo(new { IsSecret = true, HasValue = true, Value = (JsonElement?)null, Version = 1, Source = SettingSource.Store });
        set.ChangedAt.Should().NotBeNull();
        await SayAsync(await CallAsync<SetSetting, SettingInfo>(host, Set("mail:apiKey", Text(NewSecret), 1)));
        await SayAsync(await CallAsync<SetSetting, SettingInfo>(host, Set("mail:apiKey", key, 1)));
        await SayAsync(await CallAsync<SetSetting, SettingInfo>(host, Set("mail:apiKey", Text(Secret + NewSecret), 2)));
        await SayAsync(await CallAsync<SetSetting, SettingInfo>(host, Set("mail:apiKey", $$"""{"key":{{key}}}""", 2)));
        await SayAsync(await CallAsync<SetSetting, SettingInfo>(host, Set("mail:sender", key)));

        // A secret of a key that is gone: marked, with a reason, and repaired by a new value.
        await ExecuteAsync(host, "UPDATE elarion_settings SET value = 'bm90IG91cnM=' WHERE key = 'mail:apiKey'");
        var lost = await ReadAsync(host, "mail:apiKey");
        lost.UnreadableReason.Should().NotBeNullOrEmpty();
        lost.HasValue.Should().BeFalse();
        await SayAsync(await CallAsync<ListSettings, SettingList>(host, new ListSettings()));
        var repaired = await OkAsync<SetSetting, SettingInfo>(host, Set("mail:apiKey", key, lost.Version));
        repaired.UnreadableReason.Should().BeNull();
        await SayAsync(await CallAsync<ListSettings, SettingList>(host, new ListSettings()));
        (await OkAsync<ResetSetting, SettingInfo>(host, new ResetSetting { Key = "mail:apiKey", Version = repaired.Version }))
            .HasValue.Should().BeFalse();

        await using var deployed = await HostAsync(configuration: new Dictionary<string, string?> { ["mail:apiKey"] = Secret });
        var pinned = await ReadAsync(deployed, "mail:apiKey");
        pinned.Should().BeEquivalentTo(new { Access = SettingAccess.Pinned, HasValue = true, Value = (JsonElement?)null });
        await SayAsync(await CallAsync<ListSettings, SettingList>(deployed, new ListSettings()));

        var records = await RecordsAsync(host);
        records.Where(static record => record.Outcome == "Succeeded").Select(static record => record.Changes).Should().SatisfyRespectively(
            static changes => changes.Should().Contain("\"kind\":0"), static changes => changes.Should().Contain("\"kind\":1"),
            static changes => changes.Should().Contain("\"kind\":1"), static changes => changes.Should().Contain("\"kind\":2"));
        foreach (var record in records) said.Enqueue(record.ToString());

        said.Should().HaveCountGreaterThan(20).And.NotContain(static line => line.Contains(Secret) || line.Contains(NewSecret));

        ValueTask SayAsync<T>(Result<T> answer) {
            var json = host.Services.GetRequiredService<IElarionJsonSerialization>();
            said.Enqueue(answer.IsSuccess
                ? JsonSerializer.Serialize(answer.Value, json.GetTypeInfo<T>())
                : answer.Error.Message + string.Join(' ', answer.Error.Data is ValidationErrorData { Errors: { } errors } ? errors : []));
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Spec0163_FR002_FR003_WithoutAGrant_NothingIsAnsweredAndNothingChanges_AndAReaderOnlyLooks() {
        await using var host = await HostAsync();

        (await CallAsync<ListSettings, SettingList>(host, new ListSettings(), "nobody")).Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await CallAsync<SetSetting, SettingInfo>(host, Set("mail:retries", "8"), "nobody")).Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await CallAsync<ListSettings, SettingList>(host, new ListSettings(), "viewer")).IsSuccess.Should().BeTrue();
        (await CallAsync<SetSetting, SettingInfo>(host, Set("mail:retries", "8"), "viewer")).Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await CallAsync<ResetSetting, SettingInfo>(host, new ResetSetting { Key = "mail:retries", Version = 0 }, "viewer"))
            .Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await ReadAsync(host, "mail:retries")).Version.Should().Be(0);
    }

    // SC-003 for what reads through the manager: it asks the store each time.
    [Fact]
    public async Task Spec0163_FR023_AChangeOnOneNode_IsReadOnTheOther() {
        await using var host = await HostAsync();
        await using var other = fixture.CreatePeer(host, static services => SettingsModuleFixture.Compose(services));
        await using var reader = other.Services.CreateAsyncScope();
        var manager = reader.ServiceProvider.GetRequiredService<ISettingsManager>();
        (await manager.GetAsync(ModuleSettings.Retries, cancellationToken: Ct)).Should().Be(5);

        await OkAsync<SetSetting, SettingInfo>(host, Set("mail:retries", "8"));

        (await manager.GetAsync(ModuleSettings.Retries, cancellationToken: Ct)).Should().Be(8);
        (await ReadAsync(other, "mail:retries")).Version.Should().Be(1);
    }

    [Fact]
    public async Task Spec0163_FR026_TheModulesOwnAuditedOperation_HasTheSameChangeOnItsRecord() {
        await using var host = await HostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<Elarion.Auditing.AuditScope>();
        audit.Begin("mail.configure", "Mail", "op-1", null);

        await scope.ServiceProvider.GetRequiredService<ISettingsManager>().SetAsync(ModuleSettings.Sender, "a@b.c", cancellationToken: Ct);

        audit.BuildRecord(AuditOutcome.Succeeded, null).Changes.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { Property = "mail:sender", NewValue = "\"a@b.c\"" });
    }

    [Fact]
    public async Task Spec0163_FR027_WithoutAnAuditTrail_TheOperationsWork() {
        await using var host = await HostAsync(audited: false);

        (await OkAsync<SetSetting, SettingInfo>(host, Set("mail:retries", "8"))).Version.Should().Be(1);
        (await OkAsync<ResetSetting, SettingInfo>(host, new ResetSetting { Key = "mail:retries", Version = 1 })).Version.Should().Be(0);
    }

    [Fact]
    public async Task Spec0163_FR028_InADatabaseTenantsShare_ATenantSeesAndChangesNothing_AndNoTenantAndTheSystemScopeDo() {
        await using var host = await HostAsync(customize: static services => services.AddElarionTenantScoping());

        (await CallAsync<ListSettings, SettingList>(host, new ListSettings(), tenant: "north")).Error.Code.Should().Be(SettingsErrors.ApplicationWide);
        (await CallAsync<SetSetting, SettingInfo>(host, Set("mail:retries", "8"), tenant: "north")).Error.Code
            .Should().Be(SettingsErrors.ApplicationWide);
        (await CallAsync<ResetSetting, SettingInfo>(host, new ResetSetting { Key = "mail:retries", Version = 0 }, tenant: "north")).Error.Code
            .Should().Be(SettingsErrors.ApplicationWide);
        (await CallAsync<ListSettings, SettingList>(host, new ListSettings(), tenant: "*")).IsSuccess.Should().BeTrue();
        (await CallAsync<SetSetting, SettingInfo>(host, Set("mail:retries", "8"))).IsSuccess.Should().BeTrue();
    }

    // The module uses the settings, so the host registers them where it keeps its data (ADR-0306).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0163_FR005_AHostThatNamesTheModule_HasTheSettings_InItsDatabaseWhenItHasOne(bool database) {
        var builder = Composed(elarion => {
            if (database) elarion.UseSqlite("Data Source=:memory:");
            else elarion.UseInMemory();
        });
        // After AddElarion, as a host may.
        builder.Services.AddElarionSettings();
        using var host = builder.Build();
        await host.StartAsync(Ct);
        await host.StopAsync(Ct);

        host.Services.GetRequiredService<ISettingDefinitionCatalog>().All.Should().BeEmpty();
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ISettingsStore>().GetType()
            .Should().Be(database ? typeof(SqlSettingsStore) : typeof(Elarion.Settings.InProcess.InProcessSettingsStore));
    }

    [Fact]
    public void Spec0163_FR005_AHostWithoutADatabase_IsRefused_NamingTheWaysOut() {
        var build = () => Composed(static _ => { }).Build();

        build.Should().Throw<InvalidOperationException>().WithMessage(
            "*Module Settings needs ISettingsManager, and none is registered: reference Elarion.Settings, and name the database with "
            + "UsePostgreSql, UseSqlite or UseInMemory, or take \"Settings\" out of *OptInModules*");
    }

    private static HostApplicationBuilder Composed(Action<IElarionBuilder> use) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        ElarionComposition.Compose(builder, use, static elarion => {
            elarion.NameModules("Settings");
            SettingsModuleElarionModuleServices.RecordUses(elarion.Services, false);
            SettingsModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
            SettingsPackageDefaults.Register(elarion);
            SqlSettingsPackageDefaults.Register(elarion);
        }, static (services, validate) => services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
        return builder;
    }

    private Task<StoreTestHost> HostAsync(bool audited = true, IReadOnlyDictionary<string, string?>? configuration = null,
        Action<IServiceCollection>? customize = null) {
        return fixture.CreateHostAsync(StoreHost.Sql, services => {
            SettingsModuleFixture.Compose(services, configuration);
            if (audited) services.AddElarionPostgreSqlAuditing();
            customize?.Invoke(services);
        });
    }

    private static SetSetting Set(string key, string json, int version = 0) {
        return new SetSetting { Key = key, Value = JsonDocument.Parse(json).RootElement, Version = version };
    }

    private static string Text(string value) {
        return JsonSerializer.Serialize(value, SettingsTestJsonContext.Default.String);
    }

    private static IReadOnlyDictionary<string, string[]> FieldsOf(AppError error) {
        return error.Data.Should().BeOfType<ValidationErrorData>().Which.FieldErrors!;
    }

    private static async Task<SettingInfo> ReadAsync(StoreTestHost host, string key) {
        return (await OkAsync<ListSettings, SettingList>(host, new ListSettings())).Settings.Single(setting => setting.Key == key);
    }

    private static Task<Result<TResponse>> CallAsync<TRequest, TResponse>(
        StoreTestHost host, TRequest request, string role = "administrator", string? tenant = null) {
        return SettingsModuleFixture.CallAsync<TRequest, TResponse>(host.Services, request, role, tenant);
    }

    private static async Task<TResponse> OkAsync<TRequest, TResponse>(StoreTestHost host, TRequest request) {
        var result = await CallAsync<TRequest, TResponse>(host, request);
        result.IsSuccess.Should().BeTrue(result.IsSuccess ? null : $"{result.Error.Code}: {result.Error.Message}");
        return result.Value;
    }

    private static async Task ExecuteAsync(StoreTestHost host, string sql) {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<List<Record>> RecordsAsync(StoreTestHost host) {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT action, outcome, resource_type, resource_id, user_id, changes::text, details::text FROM elarion_audit_log ORDER BY id", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var records = new List<Record>();
        while (await reader.ReadAsync(Ct))
            records.Add(new Record(Text(0)!, Text(1)!, Text(2), Text(3), Text(4), Text(5), Text(6)));
        return records;

        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
    }

    private sealed record Record(
        string Action, string Outcome, string? ResourceType, string? ResourceId, string? UserId, string? Changes, string? Details);

    private sealed class Everything(ConcurrentQueue<string> said) : ILoggerProvider, ILogger {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
            said.Enqueue($"{formatter(state, exception)} {state} {exception}");
        }

        public void Dispose() { }
    }
}

/// <summary>
/// The module Settings under a store per tenant (spec 0163, FR-029): each tenant has its own values, and outside a tenant there
/// are none to operate.
/// </summary>
public sealed class SettingsModuleTenantStoreTests(SettingsModuleTenantStoreTests.TenantSettings host)
    : IClassFixture<SettingsModuleTenantStoreTests.TenantSettings> {
    [Fact]
    public async Task ATenant_HasItsOwnValue_AndOutsideATenantTheCallIsRefused() {
        var set = await SettingsModuleFixture.CallAsync<SetSetting, SettingInfo>(host.HostServices,
            new SetSetting { Key = "mail:retries", Value = JsonDocument.Parse("8").RootElement, Version = 0 }, tenant: "north");

        set.IsSuccess.Should().BeTrue(set.IsSuccess ? null : set.Error.Message);
        (await RetriesAsync("north")).Should().Be(8);
        (await RetriesAsync("south")).Should().Be(5);
        foreach (var outside in new[] { null, "*" })
            (await SettingsModuleFixture.CallAsync<ListSettings, SettingList>(host.HostServices, new ListSettings(), tenant: outside)).Error.Code
                .Should().Be(SettingsErrors.TenantRequired);
    }

    private async Task<int> RetriesAsync(string tenant) {
        var list = await SettingsModuleFixture.CallAsync<ListSettings, SettingList>(host.HostServices, new ListSettings { Search = "retries" }, tenant: tenant);
        return list.Value.Settings.Single().Value!.Value.GetInt32();
    }

    public sealed class TenantSettings() : TenantStoreTestFixture(SqliteTestServer.Default, "north", "south"), IAsyncLifetime {
        private ServiceProvider? _provider;

        public IServiceProvider HostServices => _provider!;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken cancellationToken) {
            _provider = TenantHost.Register(services => {
                services.AddLogging();
                services.AddElarionTenantStores(SqliteTenantStores.In(database.ConnectionString, database.TenantDirectory!));
                services.AddElarionSqlSettings();
                SettingsModuleFixture.Compose(services);
            }).BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }
}

/// <summary>PostgreSQL with the settings store, and the module Settings with the definitions of <see cref="ModuleSettings"/>.</summary>
public sealed class SettingsModuleFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionSqlSettings();
    }

    /// <summary>What the generated composition of a host does that names the module and has a module Mail with settings.</summary>
    internal static void Compose(IServiceCollection services, IReadOnlyDictionary<string, string?>? configuration = null) {
        SettingsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionAuditing();
        services.AddElarionAuthorization(static options => options
            .Grant("administrator", SettingSets.Operate).Grant("viewer", SettingSets.Read));
        services.AddScoped<Caller>();
        services.AddScoped<ICurrentUser>(static provider => provider.GetRequiredService<Caller>().User);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(configuration ?? new Dictionary<string, string?>()).Build());
        services.AddSingleton<ISettingValueProtector>(new FakeSettingValueProtector());
        services.ConfigureElarionJson(static json => {
            json.TypeInfoResolvers.Add(SettingsTestJsonContext.Default);
            json.TypeInfoResolvers.Add(SettingLimitsJsonContext.Default);
        });
        services.AddSingleton(new ModuleSettingDefinitions("Mail",
            [ModuleSettings.Retries, ModuleSettings.Footer, ModuleSettings.Sender, ModuleSettings.ApiKey, ModuleSettings.Smtp]));
        // The host's catalog holds the settings of a module that is switched off as well.
        services.AddElarionSettings(static options => options.AddDefinitions(
            [ModuleSettings.Title, ModuleSettings.Theme, ModuleSettings.Ghost, ModuleSettings.GhostSmtp, ModuleSettings.Retries]));
    }

    /// <summary>A caller's call through the generated pipeline; the tenant <c>*</c> is the system scope.</summary>
    internal static async Task<Result<TResponse>> CallAsync<TRequest, TResponse>(
        IServiceProvider services, TRequest request, string role = "administrator", string? tenant = null) {
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<Caller>().Role = role;
        using var entered = tenant switch {
            null => null,
            "*" => scope.ServiceProvider.GetRequiredService<ITenantContext>().SystemScope(),
            _ => scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(tenant)
        };
        return await scope.ServiceProvider.GetRequiredService<IOperation<TRequest, Result<TResponse>>>()
            .HandleAsync(request, TestContext.Current.CancellationToken);
    }

    private sealed class Caller(IPermissionGrants grants) {
        public string Role { get; set; } = "";

        public ICurrentUser User => new FakeCurrentUser { UserId = "op-1", IsAuthenticated = true, Roles = [Role], Grants = grants };
    }
}

internal static class ModuleSettings {
    public static readonly SettingDefinition<int> Retries = new("mail:retries", new SettingDefinitionOptions {
        Module = "Mail", Description = "How often a mail is tried again.", IsPinnable = true, Limits = [new RangeAttribute(0, 20)]
    }, 5);

    public static readonly SettingDefinition<string?> Footer = new("mail:footer", new SettingDefinitionOptions {
        Module = "Mail", IsNullable = true, FallbackConfigurationKey = "Mail:Footer"
    });

    public static readonly SettingDefinition<string?> Sender = new("mail:sender", new SettingDefinitionOptions {
        Module = "Mail", IsNullable = true, IsOperatorEditable = false
    });

    public static readonly SettingDefinition<string?> ApiKey = new("mail:apiKey", new SettingDefinitionOptions {
        Module = "Mail", IsNullable = true, IsSecret = true, IsPinnable = true, Limits = [new StringLengthAttribute(30)]
    });

    public static readonly SettingDefinition<LimitedSmtp?> Smtp = new("mail:smtp", new SettingDefinitionOptions { Module = "Mail", IsNullable = true });

    public static readonly SettingDefinition<string> Title = new("app:title", new SettingDefinitionOptions(), "Untitled");

    public static readonly SettingDefinition<string> Theme = new("user:theme", new SettingDefinitionOptions { Scopes = ["user"] }, "light");

    public static readonly SettingDefinition<int> Ghost = new("ghost:mode", new SettingDefinitionOptions { Module = "Ghost" }, 3);

    // The registration of the module brings what checks a record's members, and the module is off.
    public static readonly SettingDefinition<LimitedSmtp> GhostSmtp = new("ghost:smtp", new SettingDefinitionOptions {
        Module = "Ghost", LimitedRecord = typeof(LimitedSmtp)
    }, new LimitedSmtp { Host = "mail", Port = 25 });
}
