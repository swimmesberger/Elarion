using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Validation.ValidationPackageDefaults")]

namespace Elarion.Validation;

/// <summary>
/// The default registration of <c>Elarion.Validation</c> (ADR-0152): the DataAnnotations validator of every request,
/// registered whenever the package is referenced.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class ValidationPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        elarion.Services.AddElarionValidation();
    }
}
