using System.Globalization;
using AwesomeAssertions;
using Elarion.Settings;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Settings;

/// <summary>
/// The round-trip contract of the settings store on the SQL session (ADR-0145), each scenario in an EF Core host and an
/// EF-free host. A derived class per database binds the matching <see cref="ISettingsStoreFixture"/>; each test uses
/// keys and owners of its own, so the tests stay isolated on the shared database.
/// </summary>
public abstract class SqlSettingsStoreTestBase(ISettingsStoreFixture fixture) {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string UniqueKey() {
        return $"app:{Guid.NewGuid():N}";
    }

    private async Task<(StoreHostView Host, ISettingsStore Store)> StoreAsync(StoreHost kind) {
        var host = await fixture.HostAsync(kind);
        return (host, host.CreateScope().Get<ISettingsStore>());
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Elarion.Sql", "ELSQL042", Justification = "The tests pass the column names.")]
    private static async Task<object?> ColumnAsync(StoreHostView host, string column, SettingsScope scope, string key) {
        await using var verify = host.CreateScope();
        var value = await verify.Session.ExecuteScalarAsync<object>(
            $"SELECT {SqlStatement.Verbatim(column)} FROM elarion_settings WHERE kind = {scope.Kind} AND key = {key}", Ct);
        return value is DBNull ? null : value;
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SetThenGet_RoundTrips(StoreHost kind) {
        var (_, store) = await StoreAsync(kind);
        var key = UniqueKey();

        var result = await store.SetAsync(SettingsScope.Global, key, "v1", null, cancellationToken: Ct);

        result.IsSuccess.Should().BeTrue();
        result.Version.Should().Be(1);
        (await store.GetValueAsync(SettingsScope.Global, key, Ct)).Should().Be("v1");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Set_UpdatesValueAndIncrementsVersion(StoreHost kind) {
        var (_, store) = await StoreAsync(kind);
        var key = UniqueKey();

        await store.SetAsync(SettingsScope.Global, key, "v1", null, cancellationToken: Ct);
        var second = await store.SetAsync(SettingsScope.Global, key, "v2", null, cancellationToken: Ct);

        second.IsSuccess.Should().BeTrue();
        second.Version.Should().Be(2);
        (await store.GetValueAsync(SettingsScope.Global, key, Ct)).Should().Be("v2");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Set_WithStaleExpectedVersion_ReturnsConflict(StoreHost kind) {
        var (_, store) = await StoreAsync(kind);
        var key = UniqueKey();
        await store.SetAsync(SettingsScope.Global, key, "v1", null, cancellationToken: Ct);
        await store.SetAsync(SettingsScope.Global, key, "v2", null, cancellationToken: Ct);

        var result = await store.SetAsync(SettingsScope.Global, key, "v3", null, 1, Ct);

        result.Status.Should().Be(SettingWriteStatus.ConcurrencyConflict);
        (await store.GetValueAsync(SettingsScope.Global, key, Ct)).Should().Be("v2");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Set_WithMatchingExpectedVersion_Succeeds(StoreHost kind) {
        var (_, store) = await StoreAsync(kind);
        var key = UniqueKey();
        await store.SetAsync(SettingsScope.Global, key, "v1", null, cancellationToken: Ct);

        var result = await store.SetAsync(SettingsScope.Global, key, "v2", null, 1, Ct);

        result.IsSuccess.Should().BeTrue();
        result.Version.Should().Be(2);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Set_NewKey_WithExpectedExistingVersion_ReturnsConflict(StoreHost kind) {
        var (_, store) = await StoreAsync(kind);
        var key = UniqueKey();

        var result = await store.SetAsync(SettingsScope.Global, key, "v1", null, 7, Ct);

        result.Status.Should().Be(SettingWriteStatus.ConcurrencyConflict);
        (await store.GetValueAsync(SettingsScope.Global, key, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Set_ExpectedAbsent_ForAnExistingKey_ReturnsConflict(StoreHost kind) {
        var (_, store) = await StoreAsync(kind);
        var key = UniqueKey();
        await store.SetAsync(SettingsScope.Global, key, "v1", null, cancellationToken: Ct);

        var result = await store.SetAsync(SettingsScope.Global, key, "v2", null, 0, Ct);

        result.Status.Should().Be(SettingWriteStatus.ConcurrencyConflict);
        (await store.GetValueAsync(SettingsScope.Global, key, Ct)).Should().Be("v1");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Scopes_AreIsolated(StoreHost kind) {
        var (_, store) = await StoreAsync(kind);
        var key = UniqueKey();
        var user = SettingsScope.User(Guid.NewGuid().ToString());

        await store.SetAsync(SettingsScope.Global, key, "global", null, cancellationToken: Ct);
        await store.SetAsync(user, key, "user", null, cancellationToken: Ct);

        (await store.GetValueAsync(SettingsScope.Global, key, Ct)).Should().Be("global");
        (await store.GetValueAsync(user, key, Ct)).Should().Be("user");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task GlobalScope_PersistsWithEmptyOwner(StoreHost kind) {
        var (host, store) = await StoreAsync(kind);
        var key = UniqueKey();

        await store.SetAsync(SettingsScope.Global, key, "v", null, cancellationToken: Ct);

        (await ColumnAsync(host, "owner", SettingsScope.Global, key)).Should().Be(string.Empty);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ProtectionMetadata_RoundTripsThroughInsertAndUpdateAndGetAll(StoreHost kind) {
        var (_, store) = await StoreAsync(kind);
        var key = UniqueKey();
        var owner = SettingsScope.User($"owner-{Guid.NewGuid():N}");

        var created = await store.SetAsync(owner, key, "cipher-1", "scheme.v1", cancellationToken: Ct);
        var createdEntry = await store.GetAsync(owner, key, Ct);
        var updated = await store.SetAsync(owner, key, "cipher-2", "scheme.v2", cancellationToken: Ct);
        var updatedEntry = await store.GetAsync(owner, key, Ct);
        var all = await store.GetAllAsync(owner, Ct);

        created.Version.Should().Be(1);
        createdEntry!.Value.Should().Match<SettingEntry>(e => e.Value == "cipher-1" && e.Protection == "scheme.v1");
        updated.Version.Should().Be(2);
        updatedEntry!.Value.Should().Match<SettingEntry>(e => e.Value == "cipher-2" && e.Protection == "scheme.v2");
        all.Should().ContainSingle().Which.Protection.Should().Be("scheme.v2");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Protection_IsReplacedByAnUnprotectedWrite_AndByTheOptimisticPath(StoreHost kind) {
        var (_, store) = await StoreAsync(kind);
        var key = UniqueKey();
        await store.SetAsync(SettingsScope.Global, key, "cipher", "scheme.v1", cancellationToken: Ct);

        var guarded = await store.SetAsync(SettingsScope.Global, key, "cipher-b", "scheme.v2", 1, Ct);
        (await store.GetAsync(SettingsScope.Global, key, Ct))!.Value.Protection.Should().Be("scheme.v2");
        await store.SetAsync(SettingsScope.Global, key, "plain", null, cancellationToken: Ct);

        guarded.IsSuccess.Should().BeTrue();
        var entry = await store.GetAsync(SettingsScope.Global, key, Ct);
        entry!.Value.Protection.Should().BeNull();
        entry.Value.Value.Should().Be("plain");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Set_NullValue_PersistsRowWithNullValue(StoreHost kind) {
        var (host, store) = await StoreAsync(kind);
        var key = UniqueKey();

        await store.SetAsync(SettingsScope.Global, key, null, null, cancellationToken: Ct);

        (await ColumnAsync(host, "value", SettingsScope.Global, key)).Should().BeNull();
        Convert.ToInt32(await ColumnAsync(host, "version", SettingsScope.Global, key), CultureInfo.InvariantCulture)
            .Should().Be(1);
        (await store.GetAsync(SettingsScope.Global, key, Ct)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Remove_DeletesEntry(StoreHost kind) {
        var (_, store) = await StoreAsync(kind);
        var key = UniqueKey();
        await store.SetAsync(SettingsScope.Global, key, "v", null, cancellationToken: Ct);

        var removed = await store.RemoveAsync(SettingsScope.Global, key, cancellationToken: Ct);

        removed.Should().BeTrue();
        (await store.GetValueAsync(SettingsScope.Global, key, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Remove_WithStaleVersion_DoesNotRemove(StoreHost kind) {
        var (_, store) = await StoreAsync(kind);
        var key = UniqueKey();
        await store.SetAsync(SettingsScope.Global, key, "v1", null, cancellationToken: Ct);
        await store.SetAsync(SettingsScope.Global, key, "v2", null, cancellationToken: Ct);

        var removed = await store.RemoveAsync(SettingsScope.Global, key, 1, Ct);

        removed.Should().BeFalse();
        (await store.GetValueAsync(SettingsScope.Global, key, Ct)).Should().Be("v2");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Remove_WithMatchingVersion_Removes(StoreHost kind) {
        var (_, store) = await StoreAsync(kind);
        var key = UniqueKey();
        await store.SetAsync(SettingsScope.Global, key, "v1", null, cancellationToken: Ct);

        (await store.RemoveAsync(SettingsScope.Global, key, 1, Ct)).Should().BeTrue();
        (await store.GetValueAsync(SettingsScope.Global, key, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task GetAll_ReturnsOnlyEntriesInScope(StoreHost kind) {
        var (_, store) = await StoreAsync(kind);
        // A unique owner gives this test its own isolated key space on the shared database.
        var scope = SettingsScope.User(Guid.NewGuid().ToString());

        await store.SetAsync(scope, "a", "1", null, cancellationToken: Ct);
        await store.SetAsync(scope, "b", "2", null, cancellationToken: Ct);

        var all = await store.GetAllAsync(scope, Ct);

        all.Select(entry => entry.Key).Should().BeEquivalentTo("a", "b");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Set_OutsideATransaction_PublishesChangeAtOnce(StoreHost kind) {
        var (host, store) = await StoreAsync(kind);
        var key = UniqueKey();
        var token = host.Services.GetRequiredService<ISettingsChangeSource>().Watch(SettingsScope.Global, key);

        await store.SetAsync(SettingsScope.Global, key, "v", null, cancellationToken: Ct);

        token.HasChanged.Should().BeTrue();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ConcurrentUnconditionalUpdate_BothSucceed_NoConflict(StoreHost kind) {
        var host = await fixture.HostAsync(kind);
        var storeA = host.CreateScope().Get<ISettingsStore>();
        var storeB = host.CreateScope().Get<ISettingsStore>();
        var key = UniqueKey();
        await storeA.SetAsync(SettingsScope.Global, key, "v1", null, cancellationToken: Ct);

        // Both writers observe version 1 and write unconditionally (expectedVersion null); last-write-wins means
        // neither conflicts.
        var first = await storeA.SetAsync(SettingsScope.Global, key, "a", null, cancellationToken: Ct);
        var second = await storeB.SetAsync(SettingsScope.Global, key, "b", null, cancellationToken: Ct);

        first.IsSuccess.Should().BeTrue();
        second.IsSuccess.Should().BeTrue();
        // The version increments in place, so the second write lands version 3 on top of the first's version 2.
        second.Version.Should().Be(3);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ConcurrentUpdate_LosesOptimisticRace_ReturnsConflict(StoreHost kind) {
        var host = await fixture.HostAsync(kind);
        var storeA = host.CreateScope().Get<ISettingsStore>();
        var storeB = host.CreateScope().Get<ISettingsStore>();
        var key = UniqueKey();
        await storeA.SetAsync(SettingsScope.Global, key, "v1", null, cancellationToken: Ct);

        // Both writers expect the same starting version; the first wins, the second must conflict.
        var first = await storeA.SetAsync(SettingsScope.Global, key, "a", null, 1, Ct);
        var second = await storeB.SetAsync(SettingsScope.Global, key, "b", null, 1, Ct);

        first.IsSuccess.Should().BeTrue();
        second.Status.Should().Be(SettingWriteStatus.ConcurrencyConflict);
        (await storeA.GetValueAsync(SettingsScope.Global, key, Ct)).Should().Be("a");
    }
}

/// <summary>The settings-store contract on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlSettingsStoreTests(PostgreSqlSettingsStoreFixture fixture)
    : SqlSettingsStoreTestBase(fixture), IClassFixture<PostgreSqlSettingsStoreFixture>;

/// <summary>
/// The settings-store contract on SQLite (in process, so this suite always runs): the statements rely on
/// <c>ON CONFLICT</c> and <c>UPDATE … RETURNING</c>, which SQLite supports since 3.35, so the store is genuinely
/// provider-portable rather than PostgreSQL-shaped by accident.
/// </summary>
public sealed class SqliteSettingsStoreTests(SqliteSettingsStoreFixture fixture)
    : SqlSettingsStoreTestBase(fixture), IClassFixture<SqliteSettingsStoreFixture>;
