using Elarion.Abstractions.Stores;
using Elarion.StoreLoop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// The store a device is in, for what runs outside a request: a sign-in, a link, the presence of many devices. On one database it
/// is that database, and nothing is looked up.
/// </summary>
internal sealed class DeviceStores(
    IServiceScopeFactory own,
    ILogger<DeviceStores> logger,
    IStoreLoop? loop = null,
    IStoreIndex? index = null) : IDeviceStores {
    private const string Device = "device:";
    private const string Code = "device-code:";

    /// <summary>Whether devices are in several stores.</summary>
    public bool HasIndex => index is not null;

    /// <summary>Creates scopes in the store of the device; null when no store has it.</summary>
    /// <exception cref="StoreClosedException">The store is not served now.</exception>
    public ValueTask<IServiceScopeFactory?> OfAsync(string deviceId, CancellationToken cancellationToken) {
        return FindAsync(Device + deviceId, cancellationToken);
    }

    /// <summary>The same for the device a pairing code was issued for.</summary>
    public ValueTask<IServiceScopeFactory?> OfCodeAsync(string codeHash, CancellationToken cancellationToken) {
        return FindAsync(Code + codeHash, cancellationToken);
    }

    /// <summary>Whether the id is free in every store; it is then the scope's.</summary>
    public ValueTask<bool> ClaimAsync(IServiceProvider scope, string deviceId, CancellationToken cancellationToken) {
        return index?.ClaimAsync(scope, Device + deviceId, null, cancellationToken) ?? ValueTask.FromResult(true);
    }

    /// <summary>The same for a pairing code.</summary>
    public ValueTask<bool> ClaimCodeAsync(IServiceProvider scope, string codeHash, DateTimeOffset expiresAt,
        CancellationToken cancellationToken) {
        return index?.ClaimAsync(scope, Code + codeHash, expiresAt, cancellationToken) ?? ValueTask.FromResult(true);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyCollection<string>> ForAsync(IReadOnlyCollection<string> deviceIds,
        Func<IServiceProvider, string[], Task> work, CancellationToken cancellationToken) {
        if (deviceIds.Count == 0) return [];
        if (index is null) {
            await RunAsync(own, [.. deviceIds], work).ConfigureAwait(false);
            return [];
        }

        var failed = new List<string>();
        var stores = await index.FindAsync([.. deviceIds.Select(static id => Device + id)], cancellationToken).ConfigureAwait(false);
        foreach (var (_, scopes, isOpen, names) in stores) {
            if (!isOpen) continue;
            string[] mine = [.. names.Select(static name => name[Device.Length..])];
            try {
                await RunAsync(scopes, mine, work).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
                logger.LogWarning(ex, "The store of {Count} devices is not available; they are tried again.", mine.Length);
                failed.AddRange(mine);
            }
        }

        return failed;
    }

    /// <inheritdoc />
    public Task EveryAsync(Func<IServiceProvider, CancellationToken, Task> work, string what, CancellationToken cancellationToken) {
        return EveryStore.RunAsync(loop, own, async (scopes, token) => {
            await using var scope = scopes.CreateAsyncScope();
            await work(scope.ServiceProvider, token).ConfigureAwait(false);
        }, logger, what, cancellationToken);
    }

    private static async Task RunAsync(IServiceScopeFactory scopes, string[] deviceIds, Func<IServiceProvider, string[], Task> work) {
        await using var scope = scopes.CreateAsyncScope();
        await work(scope.ServiceProvider, deviceIds).ConfigureAwait(false);
    }

    private async ValueTask<IServiceScopeFactory?> FindAsync(string name, CancellationToken cancellationToken) {
        if (index is null) return own;
        if (await index.FindAsync([name], cancellationToken).ConfigureAwait(false) is not [var store]) return null;
        return store.IsOpen ? store.Scopes : throw new StoreClosedException("The store the device is in is not served now.");
    }
}
