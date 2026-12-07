namespace Elarion.Abstractions.Hosting;

/// <summary>
/// A package's default registration (ADR-0152). The package names the implementing class in its manifest,
/// <c>[assembly: AssemblyMetadata("Elarion.Manifest.PackageDefaults.v1", "Namespace.Type")]</c>, and the composition
/// entry of every host that references the package calls <see cref="Register"/> after the modules are composed, so it
/// can read which capabilities they use (<see cref="IElarionBuilder.Uses"/>) and what the host chose
/// (<see cref="IElarionBuilder.Options{TOptions}"/>, <see cref="IElarionBuilder.Database"/>).
/// </summary>
/// <remarks>
/// A default registers what the composition needs and nothing beside it: no in-memory stand-in for a store, and
/// nothing that touches infrastructure while the services are composed. It is idempotent, because a host may also
/// call the package's own registration method.
/// </remarks>
public interface IElarionPackageDefaults {
    /// <summary>The manifest key a package names its default registration under.</summary>
    public const string ManifestKey = "Elarion.Manifest.PackageDefaults.v1";

    /// <summary>Registers the package's defaults for the composition <paramref name="elarion"/>.</summary>
    static abstract void Register(IElarionBuilder elarion);
}
