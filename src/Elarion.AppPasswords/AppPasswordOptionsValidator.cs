using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Elarion.AppPasswords;

/// <summary>Refuses out-of-range <see cref="AppPasswordOptions"/> when they are first used or the host starts.</summary>
internal sealed class AppPasswordOptionsValidator : IValidateOptions<AppPasswordOptions> {
    public ValidateOptionsResult Validate(string? name, AppPasswordOptions options) {
        var failures = options.Validate().ToArray();
        return failures.Length == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
