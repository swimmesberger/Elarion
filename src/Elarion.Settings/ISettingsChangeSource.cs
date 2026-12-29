using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.Primitives;

namespace Elarion.Settings;

/// <summary>
/// Hands out <see cref="IChangeToken"/>s that fire when matching settings change, on whatever node of the host
/// (ADR-0300). It bridges to <c>IConfiguration</c> reload tokens and <c>IOptionsMonitor</c>.
/// </summary>
[UsesCapability(ElarionCapability.Settings)]
public interface ISettingsChangeSource {
    /// <summary>
    /// Returns a change token that fires when a setting changes in <paramref name="scope"/> under
    /// <paramref name="keyPrefix"/> (see <see cref="SettingsPath.IsUnderPrefix"/>). A <see langword="null"/>
    /// prefix watches the whole scope. The token is one-shot — re-watch (or use
    /// <see cref="ChangeToken.OnChange(System.Func{IChangeToken}, System.Action)"/>) to keep observing.
    /// </summary>
    IChangeToken Watch(SettingsScope scope, string? keyPrefix = null);
}
