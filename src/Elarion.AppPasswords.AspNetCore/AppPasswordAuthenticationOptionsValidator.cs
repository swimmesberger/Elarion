using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>Refuses to start a host whose app-password scheme cannot create a principal.</summary>
internal sealed class AppPasswordAuthenticationOptionsValidator(IServiceProviderIsService services)
    : IValidateOptions<AppPasswordAuthenticationOptions> {
    public ValidateOptionsResult Validate(string? name, AppPasswordAuthenticationOptions options) {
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
