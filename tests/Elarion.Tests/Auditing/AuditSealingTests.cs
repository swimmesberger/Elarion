using AwesomeAssertions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Coordination;
using Elarion.Auditing.PostgreSql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Auditing;

/// <summary>
/// Spec 0072, the sealed audit trail (ADR-0229), on PostgreSQL: a seal covers the records written since the last one
/// and carries the signature of the seal before it; verification finds a record or a seal that was changed, removed
/// or added; retention removes whole seals and says so in the chain; and a key that signed earlier seals keeps them
/// verifiable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AuditSealingTests(AuditTrailFixture fixture) : IClassFixture<AuditTrailFixture> {
    private static readonly byte[] Key = [.. Enumerable.Repeat((byte)7, 32)];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Sealing_CoversTheRecordsWrittenSinceTheLastSeal_AndChainsTheSeals(StoreHost kind) {
        await using var host = await SealedHostAsync(kind);

        await RecordAsync(host, 3);
        (await SealAsync(host)).Should().Be(3);
        await RecordAsync(host, 2);
        (await SealAsync(host)).Should().Be(2);
        (await SealAsync(host)).Should().Be(0);

        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_audit_seals")).Should().Be(2);
        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_audit_log WHERE seal_no = 1")).Should().Be(3);
        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_audit_log WHERE seal_no = 2")).Should().Be(2);
        (await host.ScalarAsync<bool>(
            """
            SELECT second.previous_signature = first.signature AND first.previous_signature IS NULL
            FROM elarion_audit_seals first, elarion_audit_seals second
            WHERE first.seal_no = 1 AND second.seal_no = 2
            """)).Should().BeTrue();

        var verification = await VerifyAsync(host);
        verification.Intact.Should().BeTrue();
        verification.Finding.Should().BeNull();
        verification.Seals.Should().Be(2);
        verification.SealedRecords.Should().Be(5);
        verification.UnsealedRecords.Should().Be(0);
        verification.Head!.Number.Should().Be(2);
        verification.Head.Signature.Should().HaveLength(64);
    }

    [Fact]
    public async Task Verification_CountsTheRecordsNoSealCoversYet() {
        await using var host = await SealedHostAsync();
        await RecordAsync(host, 2);
        await SealAsync(host);
        await RecordAsync(host, 4);

        var verification = await VerifyAsync(host);

        verification.Intact.Should().BeTrue();
        verification.SealedRecords.Should().Be(2);
        verification.UnsealedRecords.Should().Be(4);
    }

    [Fact]
    public async Task Verification_FindsAChangedRecord() {
        await using var host = await SealedHostAsync();
        await RecordAsync(host, 3);
        await SealAsync(host);
        await RecordAsync(host, 1);
        await SealAsync(host);

        await ExecuteAsync(host,
            "UPDATE elarion_audit_log SET user_id = 'someone-else' WHERE id = (SELECT min(id::text)::uuid FROM elarion_audit_log WHERE seal_no = 1)");

        var verification = await VerifyAsync(host);
        verification.Intact.Should().BeFalse();
        verification.BrokenSeal.Should().Be(1);
        verification.Finding.Should().Be("A record of seal 1 was changed.");
    }

    [Fact]
    public async Task Verification_FindsARemovedRecord() {
        await using var host = await SealedHostAsync();
        await RecordAsync(host, 3);
        await SealAsync(host);

        await ExecuteAsync(host,
            "DELETE FROM elarion_audit_log WHERE id = (SELECT min(id::text)::uuid FROM elarion_audit_log)");

        var verification = await VerifyAsync(host);
        verification.Intact.Should().BeFalse();
        verification.BrokenSeal.Should().Be(1);
        verification.Finding.Should().Contain("covers 3 record(s) and the trail has 2");
    }

    [Fact]
    public async Task Verification_FindsARecordAddedToASeal() {
        await using var host = await SealedHostAsync();
        await RecordAsync(host, 2);
        await SealAsync(host);

        await ExecuteAsync(host,
            """
            INSERT INTO elarion_audit_log (id, occurred_at_utc, action, outcome, seal_no)
            VALUES (gen_random_uuid(), now(), 'forged.action', 'Succeeded', 1)
            """);

        var verification = await VerifyAsync(host);
        verification.Intact.Should().BeFalse();
        verification.BrokenSeal.Should().Be(1);
    }

    [Fact]
    public async Task Verification_FindsASealThatWasChanged() {
        await using var host = await SealedHostAsync();
        await RecordAsync(host, 2);
        await SealAsync(host);

        // Whoever writes the database can make a digest of other records, and cannot sign it.
        await ExecuteAsync(host, "UPDATE elarion_audit_seals SET record_count = 1 WHERE seal_no = 1");

        var verification = await VerifyAsync(host);
        verification.Intact.Should().BeFalse();
        verification.BrokenSeal.Should().Be(1);
        verification.Finding.Should().Contain("signature of seal 1 does not verify");
    }

    [Fact]
    public async Task Verification_FindsASealRemovedFromTheMiddle() {
        await using var host = await SealedHostAsync();
        foreach (var _ in Enumerable.Range(0, 3)) {
            await RecordAsync(host, 1);
            await SealAsync(host);
        }

        await ExecuteAsync(host,
            "DELETE FROM elarion_audit_log WHERE seal_no = 2; DELETE FROM elarion_audit_seals WHERE seal_no = 2");

        var verification = await VerifyAsync(host);
        verification.Intact.Should().BeFalse();
        verification.BrokenSeal.Should().Be(2);
        verification.Finding.Should().Be("Seal 2 is missing: the next one in the trail is 3.");
    }

    [Fact]
    public async Task Verification_FindsRecordsWhoseSealWasRemovedFromTheEnd() {
        await using var host = await SealedHostAsync();
        await RecordAsync(host, 1);
        await SealAsync(host);
        await RecordAsync(host, 2);
        await SealAsync(host);

        await ExecuteAsync(host, "DELETE FROM elarion_audit_seals WHERE seal_no = 2");

        var verification = await VerifyAsync(host);
        verification.Intact.Should().BeFalse();
        verification.BrokenSeal.Should().BeNull();
        verification.Finding.Should().StartWith("2 record(s) carry the number of a seal the trail does not have");
    }

    [Fact]
    public async Task Sealing_MakesAsManySealsAsTheBatchSizeNeeds() {
        await using var host = await SealedHostAsync(configure: seals => seals.BatchSize = 2);
        await RecordAsync(host, 5);

        (await SealAsync(host)).Should().Be(5);

        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_audit_seals")).Should().Be(3);
        (await host.ScalarAsync<long>("SELECT max(record_count) FROM elarion_audit_seals")).Should().Be(2);
        (await VerifyAsync(host)).Intact.Should().BeTrue();
    }

    [Fact]
    public async Task Sealing_WithNothingToSeal_AsksOneStatement_AndOpensNoTransaction() {
        var trips = new RoundTrips();
        await using var host = await SealedHostAsync(services: trips.AddTo);
        await RecordAsync(host, 2);
        await SealAsync(host);
        trips.Clear();

        (await SealAsync(host)).Should().Be(0);

        trips.Sent.Should().ContainSingle(string.Join("\n", trips.Sent));
        trips.Transactions.Should().Be(0);
    }

    [Fact]
    public async Task Sealing_LeavesTheChainToTheNodeThatHoldsIt() {
        await using var host = await SealedHostAsync();
        await RecordAsync(host, 2);

        await using (var other = new NpgsqlConnection(host.ConnectionString)) {
            await other.OpenAsync(Ct);
            await using var transaction = await other.BeginTransactionAsync(Ct);
            await using (var hold = new NpgsqlCommand(
                             "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", other, transaction)) {
                hold.Parameters.Add(new NpgsqlParameter {
                    Value = AdvisoryLockKey.FrameworkText(AdvisoryLockKey.Scopes.AuditSeal, "chain")
                });
                await hold.ExecuteNonQueryAsync(Ct);
            }

            (await SealAsync(host)).Should().Be(0);
        }

        (await SealAsync(host)).Should().Be(2);
    }

    [Fact]
    public async Task Retention_OnASealedTrail_RemovesWholeSeals_RecordsThePurge_AndTheTrailStillVerifies() {
        var clock = new FakeTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var host = await SealedHostAsync(services: services => {
            services.AddSingleton<TimeProvider>(clock);
            services.AddElarionPostgreSqlAuditing(options => options.RetainFor = TimeSpan.FromDays(30));
        });
        await RecordAsync(host, 2, clock.GetUtcNow().AddDays(-40));
        await SealAsync(host);
        // One record inside the window keeps its whole seal, the older record in it included.
        await RecordAsync(host, 1, clock.GetUtcNow().AddDays(-35));
        await RecordAsync(host, 1, clock.GetUtcNow().AddDays(-1));
        await SealAsync(host);
        // Not sealed yet: retention leaves it, however old.
        await RecordAsync(host, 1, clock.GetUtcNow().AddDays(-50));

        var retention = host.Services.GetServices<IHostedService>().OfType<AuditRetentionService>().Single();
        (await retention.PurgeAsync(TimeSpan.FromDays(30), Ct)).Should().Be(2);
        (await retention.PurgeAsync(TimeSpan.FromDays(30), Ct)).Should().Be(0);

        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_audit_log")).Should().Be(3);
        (await host.ScalarAsync<long>(
            "SELECT purged_through FROM elarion_audit_seals WHERE kind = 'purge'")).Should().Be(1);
        var verification = await VerifyAsync(host);
        verification.Intact.Should().BeTrue(verification.Finding);
        verification.Seals.Should().Be(3);
        verification.SealedRecords.Should().Be(2);
        verification.UnsealedRecords.Should().Be(1);

        await SealAsync(host);
        (await VerifyAsync(host)).Intact.Should().BeTrue();
    }

    [Fact]
    public async Task RemovingASealsRecordsByHand_IsNotAPurge() {
        await using var host = await SealedHostAsync();
        await RecordAsync(host, 2);
        await SealAsync(host);

        await ExecuteAsync(host, "DELETE FROM elarion_audit_log WHERE seal_no = 1");

        (await VerifyAsync(host)).Intact.Should().BeFalse();
    }

    [Fact]
    public async Task AfterTheSigningKeyChanged_EarlierSealsVerifyWithTheirKey_AndNotWithoutIt() {
        byte[] newKey = [.. Enumerable.Repeat((byte)9, 32)];
        await using var host = await SealedHostAsync();
        await RecordAsync(host, 2);
        await SealAsync(host);

        await using (var rotated = fixture.CreatePeer(host, services => services.AddElarionAuditSealing(seals =>
                         seals.SignWith("new", newKey).VerifyWith("first", Key)))) {
            await RecordAsync(rotated, 1);
            await SealAsync(rotated);

            var verification = await VerifyAsync(rotated);
            verification.Intact.Should().BeTrue(verification.Finding);
            verification.Seals.Should().Be(2);
            (await rotated.ScalarAsync<string>("SELECT key_id FROM elarion_audit_seals WHERE seal_no = 2"))
                .Should().Be("new");
        }

        await using var forgetful = fixture.CreatePeer(host, services =>
            services.AddElarionAuditSealing(seals => seals.SignWith("new", newKey)));
        var broken = await VerifyAsync(forgetful);
        broken.Intact.Should().BeFalse();
        broken.BrokenSeal.Should().Be(1);
        broken.Finding.Should().Contain("key 'first'");
    }

    // Spec 0164, FR-003. The digest and the signature were computed outside this code, from the description of layout 1 and the
    // key "first": seals that applications made with an earlier build have these bytes.
    private const string SealedUnderLayout1 =
        """
        INSERT INTO elarion_audit_log (id, occurred_at_utc, action, module, user_id, resource_type, resource_id,
            parent_resource_type, parent_resource_id, outcome, error_kind, correlation_id, changes, details, seal_no)
        VALUES ('0196a000-0000-7000-8000-000000000001', '2026-06-01T08:00:00.123456Z', 'properties.update', 'Properties', 'user-1',
                'properties', '42', 'portfolios', '7', 'Succeeded', NULL, '4bf92f3577b34da6a3ce929d0e0e4736',
                '[{"entity":"Property","property":"Straße","oldValue":"A","newValue":"B"}]', '{"note":"x"}', 1),
               ('0196a000-0000-7000-8000-000000000002', '2026-06-01T08:00:05Z', 'imports.run', NULL, NULL,
                NULL, NULL, NULL, NULL, 'Failed', 'Conflict', NULL, NULL, NULL, 1);
        INSERT INTO elarion_audit_seals (seal_no, kind, sealed_at_utc, record_count, last_occurred_at_utc, records_digest,
            purged_through, key_id, previous_signature, signature)
        VALUES (1, 'seal', '2026-06-01T08:01:00Z', 2, '2026-06-01T08:00:05Z',
                '\x27665cbf26b64b01e0e391facdccd69cf322f48b18ea397db3ef3cb32a602cfb', NULL, 'first', NULL,
                '\x5d08ffdcb7349e6cd77c314ab04c69731127b2d9f1f021d2a1cf40f7c7c519c8');
        """;

    [Fact]
    public async Task Spec0164_FR003_ASealOfTheLayoutBefore_VerifiesAsBefore_AndNewSealsFollowIt() {
        await using var host = await SealedHostAsync();
        await ExecuteAsync(host, SealedUnderLayout1);

        var before = await VerifyAsync(host);
        await RecordAsync(host, 3);
        await SealAsync(host);
        var after = await VerifyAsync(host);

        before.Finding.Should().BeNull();
        before.SealedRecords.Should().Be(2);
        after.Finding.Should().BeNull();
        after.Seals.Should().Be(2);
        after.SealedRecords.Should().Be(5);
    }

    [Fact]
    public async Task Spec0164_FR003_AChangedTenant_IsFound_UnderTheNewLayout() {
        await using var host = await SealedHostAsync();
        await RecordAsync(host, 2, tenant: "north");
        await SealAsync(host);
        (await VerifyAsync(host)).Intact.Should().BeTrue();

        await ExecuteAsync(host, "UPDATE elarion_audit_log SET tenant_id = 'south' WHERE resource_id = '1'");

        var verification = await VerifyAsync(host);
        verification.Intact.Should().BeFalse();
        verification.Finding.Should().Be("A record of seal 1 was changed.");
    }

    [Fact]
    public async Task Spec0164_FR003_ATenantUnderTheLayoutBefore_IsCounted_AndNotCalledAltered() {
        // What a node of the build before leaves while a deployment runs: it seals a record that a node of the new build wrote.
        await using var host = await SealedHostAsync();
        await ExecuteAsync(host, SealedUnderLayout1);
        await ExecuteAsync(host, "UPDATE elarion_audit_log SET tenant_id = 'north' WHERE action = 'imports.run'");

        var verification = await VerifyAsync(host);

        verification.Intact.Should().BeTrue();
        verification.TenantNotCovered.Should().Be(1);
    }

    [Fact]
    public async Task Spec0164_FR003_AVerificationOfNewSealsAlone_CountsNoUncoveredTenant() {
        await using var host = await SealedHostAsync();
        await RecordAsync(host, 2, tenant: "north");
        await SealAsync(host);

        (await VerifyAsync(host)).TenantNotCovered.Should().Be(0);
    }

    [Fact]
    public async Task ATrailThatIsNotSealed_KeepsItsTableAsItWas() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);

        (await host.ScalarAsync<long>(
            """
            SELECT count(*) FROM information_schema.columns
            WHERE table_name = 'elarion_audit_log' AND column_name = 'seal_no'
            """)).Should().Be(0);
        host.Services.GetService<IAuditTrailVerifier>().Should().BeNull();
    }

    [Fact]
    public void Sealing_WithoutAKey_IsRefusedWhenTheSignerIsBuilt() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionAuditSealing();
        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IAuditSealSigner>();

        act.Should().Throw<InvalidOperationException>().WithMessage("Sealing the audit trail needs a key*SignWith*");
    }

    [Fact]
    public void Sealing_RefusesAKeyShorterThanItsHash_AndASecondSigningKey() {
        var shortKey = () => new AuditSealOptions().SignWith("k", new byte[16]);
        var twoKeys = () => new AuditSealOptions().SignWith("a", Key).SignWith("b", Key);
        var oneIdTwoKeys = () => new AuditSealOptions().SignWith("a", Key).VerifyWith("a", new byte[32]);

        shortKey.Should().Throw<ArgumentException>().WithMessage("*at least 32 bytes*");
        twoKeys.Should().Throw<ArgumentException>().WithMessage("*already signed with the key 'a'*");
        oneIdTwoKeys.Should().Throw<ArgumentException>().WithMessage("*already names another seal key*");
    }

    [Fact]
    public void ASignerTheHostRegistered_Wins_AndTheSealingRegistersOnce() {
        var services = new ServiceCollection();
        services.AddSingleton<IAuditSealSigner, HostSigner>();
        services.AddElarionAuditSealing();
        services.AddElarionAuditSealing();

        services.Where(descriptor => descriptor.ServiceType == typeof(IAuditSealSigner)).Should().ContainSingle()
            .Which.ImplementationType.Should().Be<HostSigner>();
        services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService)).Should().ContainSingle()
            .Which.ImplementationType.Should().Be<AuditSealService>();
        services.Where(descriptor => descriptor.ServiceType == typeof(IAuditTrailVerifier)).Should().ContainSingle()
            .Which.Lifetime.Should().Be(ServiceLifetime.Scoped);
    }

    private Task<StoreTestHost> SealedHostAsync(
        StoreHost kind = StoreHost.Sql,
        Action<AuditSealOptions>? configure = null,
        Action<IServiceCollection>? services = null) {
        return fixture.CreateHostAsync(kind, collection => {
            services?.Invoke(collection);
            collection.AddElarionAuditSealing(seals => {
                seals.SignWith("first", Key);
                configure?.Invoke(seals);
            });
        });
    }

    private static async Task RecordAsync(StoreTestHost host, int count, DateTimeOffset? occurredAt = null,
        string? tenant = null) {
        await using var scope = host.CreateScope();
        var trail = scope.Get<IAuditTrail>();
        for (var i = 0; i < count; i++)
            await trail.RecordDetachedAsync(new AuditRecord {
                Id = Guid.CreateVersion7(), OccurredAt = occurredAt ?? DateTimeOffset.UtcNow,
                Action = "properties.update", Module = "Properties", UserId = "user-1", TenantId = tenant,
                ResourceType = "properties",
                ResourceId = i.ToString(), Outcome = AuditOutcome.Succeeded
            }, Ct);
    }

    private static Task<int> SealAsync(StoreTestHost host) {
        return host.Services.GetRequiredService<AuditSealer>()
            .SealAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), Ct);
    }

    private static async Task<AuditTrailVerification> VerifyAsync(StoreTestHost host) {
        await using var scope = host.CreateScope();
        return await scope.Get<IAuditTrailVerifier>().VerifyAsync(Ct);
    }

    private static async Task ExecuteAsync(StoreTestHost host, string sql) {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private sealed class HostSigner : IAuditSealSigner {
        public string KeyId => "host";

        public ValueTask<byte[]> SignAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken) {
            throw new NotSupportedException();
        }

        public ValueTask<bool> VerifyAsync(
            string keyId, ReadOnlyMemory<byte> content, ReadOnlyMemory<byte> signature, CancellationToken cancellationToken) {
            throw new NotSupportedException();
        }
    }
}
