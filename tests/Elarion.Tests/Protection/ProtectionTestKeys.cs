using Elarion.Abstractions.Protection;
using Elarion.DataProtection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.Protection;

/// <summary>A key ring in a directory of its own, and the column protector over it, as a host builds them.</summary>
internal sealed class ProtectionTestKeys : IDisposable {
    private readonly DirectoryInfo _directory = System.IO.Directory.CreateTempSubdirectory("elarion-column-keys-");

    public DirectoryInfo Directory => _directory;

    /// <summary>A fresh provider over the key ring: a process of its own, with its own key-ring cache.</summary>
    public ServiceProvider BuildProvider() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection().SetApplicationName("elarion-tests").PersistKeysToFileSystem(_directory);
        services.AddElarionColumnProtection();
        return services.BuildServiceProvider();
    }

    /// <summary>A protector over an in-memory key ring no other test shares.</summary>
    public static IColumnProtector Ephemeral() {
        return new DataProtectionColumnProtector(new EphemeralDataProtectionProvider());
    }

    public void Dispose() {
        _directory.Delete(true);
    }
}
