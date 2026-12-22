using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>Refuses to start a host whose scheme forwards to itself or cannot create a person's principal.</summary>
/// <typeparam name="TOptions">The options of the scheme.</typeparam>
internal sealed class AppPasswordSchemeOptionsValidator<TOptions>(IServiceProviderIsService services)
    : IValidateOptions<TOptions> where TOptions : AppPasswordSchemeOptions {
    public ValidateOptionsResult Validate(string? name, TOptions options) {
        if (options.ForwardWithoutCredentialTo is { } target && string.Equals(target, name, StringComparison.Ordinal))
            return ValidateOptionsResult.Fail(
                $"The scheme '{name}' cannot forward the requests without its credential to itself.");
        if (options.Events.OnCreatePrincipal is not null
            || options.EventsType is not null
            || services.IsService(typeof(IAppPasswordPrincipalFactory)))
            return ValidateOptionsResult.Success;
        return ValidateOptionsResult.Fail(AppPasswordAuthenticationEvents.MissingPrincipalMessage(name ?? ""));
    }
}
