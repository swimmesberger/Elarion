using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Settings;
using Elarion.Abstractions.Validation;
using Elarion.Auditing;
using Elarion.Fields;
using Elarion.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Settings;

/// <summary>
/// Spec 0163, FR-018, FR-019 and FR-024 to FR-026: the limits a declaration states hold for every writer and for no reader,
/// and an audited operation's record says what a write changed, except for a secret.
/// </summary>
public sealed class SettingLimitsTests {
    private const string Password = "hunter2-and-more";

    private static readonly SettingDefinition<int> Retries = new("mail:retries", new SettingDefinitionOptions {
        Description = "How often a mail is tried again.", IsPinnable = true, FallbackConfigurationKey = "Mail:Retries",
        Limits = [new RangeAttribute(0, 20)]
    }, 5);

    private static readonly SettingDefinition<LimitedSmtp?> Smtp = new("mail:smtp", new SettingDefinitionOptions {
        IsNullable = true, LimitedRecord = typeof(LimitedSmtp)
    });

    private static readonly SettingDefinition<LimitedSmtp[]> Mirrors = new("mail:mirrors", new SettingDefinitionOptions {
        LimitedRecord = typeof(LimitedSmtp)
    });

    private static readonly SettingDefinition<LimitedMode> Mode = new("mail:mode", new SettingDefinitionOptions(), LimitedMode.Off);

    private static readonly SettingDefinition<string?> ApiKey = new("mail:apiKey", new SettingDefinitionOptions {
        IsNullable = true, IsSecret = true, IsOperatorEditable = false, Limits = [new StringLengthAttribute(40) { MinimumLength = 8 }]
    });

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryWriter_IsRefusedAValueThatBreaksALimit_AndNothingIsStored() {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<ISettingsManager>();

        var typed = await manager.SetAsync(Retries, 50, cancellationToken: Ct);
        var json = await manager.SetJsonAsync(Retries, "50", cancellationToken: Ct);
        var together = await manager.ApplyAsync(new SettingChanges().Set(Mode, LimitedMode.On).Set(Retries, 50), cancellationToken: Ct);

        foreach (var error in new[] { typed.Error, json.Error, together.Error }) {
            error.Kind.Should().Be(ErrorKind.Validation);
            error.Code.Should().Be(SettingErrorCodes.InvalidValue);
            FieldsOf(error).Should().ContainSingle().Which.Should().Match<KeyValuePair<string, string[]>>(static field =>
                field.Key == "mail:retries" && field.Value.Single().Contains("between 0 and 20"));
        }

        (await manager.GetResolvedAsync(Retries, cancellationToken: Ct)).Source.Should().Be(SettingSource.Default);
        (await manager.GetResolvedAsync(Mode, cancellationToken: Ct)).Source
            .Should().Be(SettingSource.Default, "a refused form writes nothing");
        (await manager.SetAsync(Retries, 20, cancellationToken: Ct)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task ARecord_IsRefusedByTheLimitsOfItsMembers_WhichTheErrorNames() {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<ISettingsManager>();

        var one = await manager.SetAsync(Smtp, new LimitedSmtp { Host = "mail", Port = 0 }, cancellationToken: Ct);
        var second = await manager.SetAsync(Mirrors,
            [new LimitedSmtp { Host = "a", Port = 25 }, new LimitedSmtp { Host = "b", Port = 0 }], cancellationToken: Ct);

        FieldsOf(one.Error).Keys.Should().Equal("mail:smtp.port");
        FieldsOf(second.Error).Keys.Should().Equal("mail:mirrors[1].port");
        (await manager.SetAsync(Smtp, null, cancellationToken: Ct)).IsSuccess.Should().BeTrue("the declared type takes null");
        (await manager.SetAsync(Smtp, new LimitedSmtp { Host = "mail", Port = 25 }, cancellationToken: Ct)).IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"port":25}""", "mail:smtp.host", RequestBodyRefusalText.Required)]
    [InlineData("""{"host":"mail","port":"many"}""", "mail:smtp.port", RequestBodyRefusalText.Invalid)]
    [InlineData("""{"host":""", "mail:smtp", "The value is no JSON.")]
    [InlineData("""[]""", "mail:smtp", RequestBodyRefusalText.Invalid)]
    public async Task JsonThatIsNoValueOfTheType_IsRefused_NamingTheMember(string json, string field, string message) {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();

        var write = await scope.ServiceProvider.GetRequiredService<ISettingsManager>().SetJsonAsync(Smtp, json, cancellationToken: Ct);

        write.Error.Code.Should().Be(SettingErrorCodes.InvalidValue);
        FieldsOf(write.Error).Should().ContainSingle().Which.Should().Match<KeyValuePair<string, string[]>>(entry =>
            entry.Key == field && entry.Value.Single() == message);
    }

    [Fact]
    public async Task Json_IsStoredAsTheApplicationWouldHaveWrittenIt() {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<ISettingsManager>();

        (await manager.SetJsonAsync(Smtp, """{ "port": 25, "host": "mail" }""", cancellationToken: Ct)).IsSuccess.Should().BeTrue();
        (await manager.SetJsonAsync(Mode, "1", cancellationToken: Ct)).IsSuccess.Should().BeTrue();

        var stored = (await manager.DescribeAsync(cancellationToken: Ct)).ToDictionary(static setting => setting.Key);
        stored["mail:smtp"].ValueJson.Should().Be("""{"host":"mail","port":25}""");
        stored["mail:mode"].ValueJson.Should().Be("\"On\"");
        (await manager.SetJsonAsync(Mode, "7", cancellationToken: Ct)).Error.Code.Should().Be(SettingErrorCodes.InvalidValue);
        (await manager.SetJsonAsync(Mode, "null", cancellationToken: Ct)).Error.Code.Should().Be(SettingErrorCodes.InvalidValue);
        (await manager.SetJsonAsync(Mirrors, "null", cancellationToken: Ct)).Error.Code.Should().Be(SettingErrorCodes.InvalidValue);
        (await manager.SetJsonAsync(Smtp, "null", cancellationToken: Ct)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task AValueStoredBeforeTheLimit_IsReadAsBefore_AndMarked() {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISettingsStore>()
            .SetAsync(SettingsScope.Global, Retries.Key, "50", null, cancellationToken: Ct);
        var manager = scope.ServiceProvider.GetRequiredService<ISettingsManager>();

        (await manager.GetAsync(Retries, cancellationToken: Ct)).Should().Be(50);
        var described = await manager.DescribeAsync(cancellationToken: Ct);

        described.Single(static setting => setting.Key == "mail:retries").Should().BeEquivalentTo(new {
            ValueJson = "50", IsOutOfLimits = true, IsUnreadable = false, Version = 1
        });
        described.Where(static setting => setting.Key != "mail:retries").Should().OnlyContain(static setting => !setting.IsOutOfLimits);
    }

    [Fact]
    public async Task ADescription_SaysWhereTheValueComesFrom_AndWhatAFormAsksFor() {
        await using var provider = Build(new Dictionary<string, string?> { ["mail:retries"] = "7" });
        await using var scope = provider.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<ISettingsManager>();

        var pinned = (await manager.DescribeAsync(cancellationToken: Ct)).Single(static setting => setting.Key == "mail:retries");

        pinned.Should().BeEquivalentTo(new {
            Module = (string?)null, IsPinned = true, ValueJson = "7", ConfigurationKey = "mail:retries", EnvironmentVariable = "mail__retries",
            ChangedAt = (DateTimeOffset?)null, IsOperatorEditable = true
        });
        pinned.Field.Should().BeEquivalentTo(new { Kind = ValueFieldKind.Integer, IsRequired = true, Minimum = "0", Maximum = "20" });

        await using var deployed = Build(new Dictionary<string, string?> { ["Mail:Retries"] = "7", ["other"] = "x" }, pinned: false);
        await using var other = deployed.CreateAsyncScope();
        var fallback = (await other.ServiceProvider.GetRequiredService<ISettingsManager>().DescribeAsync(cancellationToken: Ct))
            .Single(static setting => setting.Key == "send:retries");
        fallback.Source.Should().Be(SettingSource.ConfigurationFallback);
        fallback.EnvironmentVariable.Should().Be("Mail__Retries");
    }

    [Fact]
    public async Task ADeployedValueThatIsNone_IsMarkedUnreadable_AndDoesNotBreakTheList() {
        await using var provider = Build(new Dictionary<string, string?> { ["mail:retries"] = "many" });
        await using var scope = provider.CreateAsyncScope();

        var described = (await scope.ServiceProvider.GetRequiredService<ISettingsManager>().DescribeAsync(cancellationToken: Ct))
            .Single(static setting => setting.Key == "mail:retries");

        described.Should().BeEquivalentTo(new { IsPinned = true, IsUnreadable = true, ValueJson = (string?)null, IsOutOfLimits = false });
        described.UnreadableReason.Should().NotBeNullOrEmpty().And.NotContain("many");
    }

    [Fact]
    public async Task AnAuditedWrite_SaysFromWhichValueToWhich() {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<ISettingsManager>();

        var changes = await RecordAsync(scope, async () => {
            await manager.SetAsync(Retries, 8, cancellationToken: Ct);
            await manager.SetJsonAsync(Retries, "9", cancellationToken: Ct);
            await manager.SetAsync(Retries, 9, cancellationToken: Ct);
            await manager.SetAsync(Retries, 50, cancellationToken: Ct);
            await manager.ApplyAsync(new SettingChanges().Set(Mode, LimitedMode.On), cancellationToken: Ct);
            await manager.ResetAsync(Retries, cancellationToken: Ct);
            await manager.ResetAsync(Retries, cancellationToken: Ct);
        });

        changes.Select(static change => (change.Entity, change.Property, change.OldValue, change.NewValue, change.Kind)).Should().Equal(
            ("Setting", "mail:retries", "5", "8", AuditChangeKind.Modified),
            ("Setting", "mail:retries", "8", "9", AuditChangeKind.Modified),
            ("Setting", "mail:mode", "\"Off\"", "\"On\"", AuditChangeKind.Modified),
            ("Setting", "mail:retries", "9", "5", AuditChangeKind.Modified));
    }

    [Fact]
    public async Task TheRecordOfASecret_SaysThatItWasSetReplacedOrRemoved_AndHoldsNoValue() {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<ISettingsManager>();
        AppError? refused = null;

        var changes = await RecordAsync(scope, async () => {
            await manager.SetAsync(ApiKey, Password, cancellationToken: Ct);
            // The same value again: the record cannot say so without comparing secrets, and says that it was replaced.
            await manager.SetAsync(ApiKey, Password, cancellationToken: Ct);
            refused = (await manager.SetAsync(ApiKey, "secret", cancellationToken: Ct)).Error;
            await manager.ResetAsync(ApiKey, cancellationToken: Ct);
        });

        changes.Select(static change => (change.Property, change.OldValue, change.NewValue, change.Kind)).Should().Equal(
            ("mail:apiKey", null, null, AuditChangeKind.Added),
            ("mail:apiKey", null, null, AuditChangeKind.Modified),
            ("mail:apiKey", null, null, AuditChangeKind.Deleted));
        refused!.Code.Should().Be(SettingErrorCodes.InvalidValue);
        FieldsOf(refused).Values.SelectMany(static messages => messages).Should().NotContain(static message => message.Contains("secret"));
    }

    [Fact]
    public async Task WithoutAnAuditedOperation_AWriteReadsNothingFirst_AndWorks() {
        await using var provider = Build(audited: false);
        await using var scope = provider.CreateAsyncScope();

        (await scope.ServiceProvider.GetRequiredService<ISettingsManager>().SetAsync(Retries, 8, cancellationToken: Ct))
            .IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task ResettingWithTheVersion0_ExpectsThatNothingIsStored() {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<ISettingsManager>();

        (await manager.ResetAsync(Retries, expectedVersion: 0, cancellationToken: Ct)).Value.Should().BeFalse();
        await manager.SetAsync(Retries, 8, cancellationToken: Ct);
        (await manager.ResetAsync(Retries, expectedVersion: 0, cancellationToken: Ct)).Error.Code
            .Should().Be(SettingErrorCodes.ConcurrencyConflict);
        (await manager.GetAsync(Retries, cancellationToken: Ct)).Should().Be(8);
    }

    [Theory]
    [InlineData("Mail", true, true)]
    [InlineData("Mail", false, false)]
    [InlineData(null, false, false)]
    // Switched off: its registration, which brings what checks the record, did not run.
    [InlineData("Ghost", false, true)]
    public async Task AHostThatDoesNotCheckTheRecordOfASetting_IsRefusedAtStart(string? module, bool validated, bool starts) {
        await using var provider = SettingsTestHost.Build(customize: services => {
            services.AddSingleton(new ModuleSettingDefinitions("Mail", []));
            services.AddElarionSettings(options => options.AddDefinitions([
                new SettingDefinition<LimitedSmtp?>("post:smtp", new SettingDefinitionOptions { Module = module, LimitedRecord = typeof(LimitedSmtp) })
            ]));
            if (validated) services.AddScoped<IRequestValidator, SmtpValidator>();
            else services.AddScoped<IRequestValidator, KnowsNothing>();
        });
        var start = async () => {
            foreach (var service in provider.GetServices<IHostedService>()) await service.StartAsync(Ct);
        };

        if (starts) await start.Should().NotThrowAsync();
        else (await start.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*'post:smtp'*Elarion.Validation*");
    }

    private static async Task<IReadOnlyList<AuditChange>> RecordAsync(AsyncServiceScope scope, Func<Task> work) {
        var audit = scope.ServiceProvider.GetRequiredService<AuditScope>();
        audit.Begin("mail.configure", "Mail", "u-1", null);
        await work();
        var record = audit.BuildRecord(AuditOutcome.Succeeded, null);
        audit.End();
        return record.Changes ?? [];
    }

    private static IReadOnlyDictionary<string, string[]> FieldsOf(AppError error) {
        return error.Data.Should().BeOfType<ValidationErrorData>().Which.FieldErrors!;
    }

    private static ServiceProvider Build(IReadOnlyDictionary<string, string?>? configuration = null, bool audited = true,
        bool pinned = true, Action<IServiceCollection>? customize = null) {
        return SettingsTestHost.Build(configuration, customize: services => {
            services.ConfigureElarionJson(static json => json.TypeInfoResolvers.Add(SettingLimitsJsonContext.Default));
            services.AddElarionSettings(options => {
                options.AddDefinitions([Smtp, Mirrors, Mode, ApiKey]);
                options.AddDefinitions([pinned ? Retries : new SettingDefinition<int>("send:retries",
                    new SettingDefinitionOptions { FallbackConfigurationKey = "Mail:Retries" }, 5)]);
            });
            services.AddScoped<IRequestValidator, SmtpValidator>();
            if (audited) {
                services.AddScoped<AuditScope>();
                services.AddScoped<IAuditScope>(static provider => provider.GetRequiredService<AuditScope>());
            }

            customize?.Invoke(services);
        });
    }

    private static class RequestBodyRefusalText {
        public const string Required = Elarion.Abstractions.Serialization.RequestBodyRefusal.Required;
        public const string Invalid = Elarion.Abstractions.Serialization.RequestBodyRefusal.InvalidValue;
    }

    // Stands in for the generated resolver, which a test assembly does not have; the generator's tests cover that one.
    private sealed class SmtpValidator : IRequestValidator {
        public ValueTask<RequestValidationErrors?> ValidateAsync(Type requestType, object request, CancellationToken cancellationToken) {
            return new ValueTask<RequestValidationErrors?>(((LimitedSmtp)request).Port is >= 1 and <= 65535
                ? null
                : new RequestValidationErrors {
                    FieldErrors = new Dictionary<string, string[]> { ["port"] = ["The port must be between 1 and 65535."] }
                });
        }

        public bool HasMetadata(Type type) => type == typeof(LimitedSmtp);
    }

    private sealed class KnowsNothing : IRequestValidator {
        public ValueTask<RequestValidationErrors?> ValidateAsync(Type requestType, object request, CancellationToken cancellationToken) {
            return default;
        }

        public bool HasMetadata(Type type) => false;
    }
}

internal sealed record LimitedSmtp {
    public required string Host { get; init; }

    [Range(1, 65535)]
    public int Port { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<LimitedMode>))]
internal enum LimitedMode {
    Off,
    On
}

[JsonSerializable(typeof(LimitedSmtp[]))]
[JsonSerializable(typeof(LimitedMode))]
internal sealed partial class SettingLimitsJsonContext : JsonSerializerContext;
