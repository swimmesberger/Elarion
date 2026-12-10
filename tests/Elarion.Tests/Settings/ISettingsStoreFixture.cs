using Elarion.Tests.Infrastructure;

namespace Elarion.Tests.Settings;

/// <summary>
/// The database the provider-neutral settings-store suites run against (ADR-0145: the store keeps its table on
/// PostgreSQL and SQLite). One fixture per database hands out a host per <see cref="StoreHost"/> whose settings table
/// was created by the store's migration stream.
/// </summary>
public interface ISettingsStoreFixture {
    /// <summary>The shared host of <paramref name="kind"/>; skips the test when the database cannot start.</summary>
    Task<StoreHostView> HostAsync(StoreHost kind);
}
