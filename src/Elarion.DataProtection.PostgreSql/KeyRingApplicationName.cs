using Microsoft.AspNetCore.DataProtection.Infrastructure;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>
/// The application name of a host that sets none (ADR-0261, decision 5): a fixed one instead of Data Protection's, which is
/// the content root and changes with the directory. In Development without a master key it stays Data Protection's.
/// </summary>
internal sealed class KeyRingApplicationName(IOptions<KeyRingOptions> options, IHostEnvironment? environment = null)
    : IApplicationDiscriminator {
    /// <summary>What a host that sets no name is called. Stored data: whatever was protected carries it.</summary>
    public const string Unset = "Elarion.DataProtection.PostgreSql";

    public string? Discriminator =>
        KeyRingConfiguration.StaysOnTheMachine(options.Value, environment) ? ContentRoot(environment) : Unset;

    /// <summary>The name Data Protection gives a host that sets none: its content root, with a separator at the end.</summary>
    public static string? ContentRoot(IHostEnvironment? environment) {
        var path = environment?.ContentRootPath.Trim();
        return string.IsNullOrEmpty(path) || Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
    }
}
