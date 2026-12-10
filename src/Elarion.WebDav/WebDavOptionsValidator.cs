using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Elarion.WebDav;

/// <summary>Refuses out-of-range <see cref="WebDavOptions"/> when they are first used or the host starts.</summary>
internal sealed class WebDavOptionsValidator : IValidateOptions<WebDavOptions> {
    public ValidateOptionsResult Validate(string? name, WebDavOptions options) {
        var failures = options.Validate().ToArray();
        return failures.Length == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
