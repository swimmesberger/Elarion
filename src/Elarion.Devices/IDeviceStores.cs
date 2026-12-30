using System.ComponentModel;

namespace Elarion.Devices;

/// <summary>
/// The stores the devices are in, for a package that keeps something of its own about devices of several of them. On a host with one
/// database it is that database. <c>AddElarionPostgreSqlDevices</c> alone registers it.
/// </summary>
/// <remarks>For a package beside <c>Elarion.Devices</c>; an application reads devices with <see cref="IDevices"/>.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IDeviceStores {
    /// <summary>
    /// Runs the work once in each store that has some of the devices, in a scope of its own. A store that is closed is left out; one that
    /// fails is logged and does not stop the others.
    /// </summary>
    /// <param name="deviceIds">The devices.</param>
    /// <param name="work">The work, given the services of the scope and the devices of its store.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The devices whose store failed.</returns>
    ValueTask<IReadOnlyCollection<string>> ForAsync(IReadOnlyCollection<string> deviceIds, Func<IServiceProvider, string[], Task> work,
        CancellationToken cancellationToken);

    /// <summary>Runs the work once in every store. On several, one that fails is logged and does not stop the others.</summary>
    /// <param name="work">The work, given the services of a scope in the store; several stores are visited at once.</param>
    /// <param name="what">What failed, as the log names it.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task EveryAsync(Func<IServiceProvider, CancellationToken, Task> work, string what, CancellationToken cancellationToken);
}
