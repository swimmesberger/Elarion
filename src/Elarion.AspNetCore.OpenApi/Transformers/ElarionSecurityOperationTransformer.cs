using System.Text;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Dispatch;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Elarion.AspNetCore.OpenApi.Transformers;

/// <summary>
/// Gives each operation the security requirement that decides it (ADR-0238) and lists the schemes it names under
/// <c>components.securitySchemes</c>. A route that allows anonymous callers is open. A route whose endpoint carries
/// authorization metadata, or falls under the host's fallback policy, or whose handler requires a caller (its
/// <see cref="OperationClientMetadata"/>), requires one of its schemes: the authentication schemes its effective policy
/// names, or the default authenticate scheme. Any other route has no requirement.
/// </summary>
/// <remarks>
/// A scheme is described by its registered <see cref="AuthenticationSchemeDescription"/>, else by its handler: the
/// cookie handler as an API key in its cookie, and the bearer-token and JWT bearer handlers as HTTP bearer, matched by
/// type name because the first is internal and the second lives in a package this one does not reference. A scheme
/// described as nothing a client sends is left out; one that is not described is left out and reported once. The
/// requirement lists no scopes: a permission is not an OAuth scope a token is granted.
/// </remarks>
internal sealed class ElarionSecurityOperationTransformer(ILogger<ElarionSecurityOperationTransformer> logger)
    : IOpenApiOperationTransformer {
    private const string BearerTokenHandler = "Microsoft.AspNetCore.Authentication.BearerToken.BearerTokenHandler";
    private const string JwtBearerHandler = "Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerHandler";

    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);

    public async Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken) {
        var metadata = context.Description.ActionDescriptor.EndpointMetadata;
        if (metadata.OfType<IAllowAnonymous>().Any()) {
            operation.Security = Open();
            return;
        }

        var services = context.ApplicationServices;
        var policy = await EffectivePolicyAsync(metadata, services).ConfigureAwait(false);
        var handler = metadata.OfType<OperationClientMetadata>().LastOrDefault();
        if (policy is null) {
            if (handler is { AllowAnonymous: true })
                operation.Security = Open();
            if (handler is not { RequiresAuthentication: true, AllowAnonymous: false })
                return;
        }

        var schemes = new List<string>();
        if (policy is { AuthenticationSchemes.Count: > 0 })
            schemes.AddRange(policy.AuthenticationSchemes);
        else if (services.GetService<IAuthenticationSchemeProvider>() is { } provider
                 && await provider.GetDefaultAuthenticateSchemeAsync().ConfigureAwait(false) is { } defaultScheme)
            schemes.Add(defaultScheme.Name);

        var requirements = new List<OpenApiSecurityRequirement>();
        foreach (var scheme in schemes.Distinct(StringComparer.Ordinal)) {
            if (await DescribeAsync(scheme, services).ConfigureAwait(false) is not { } description)
                continue;

            var id = ComponentId(scheme);
            var document = context.Document!;
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>(StringComparer.Ordinal);
            document.Components.SecuritySchemes.TryAdd(id, description);
            requirements.Add(new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(id, document)] = [] });
        }

        if (requirements.Count > 0)
            operation.Security = requirements;
    }

    // An empty list says that the operation needs no credential, and overrides a default a document transformer adds.
    private static List<OpenApiSecurityRequirement> Open() {
        return [];
    }

    // The policy the authorization middleware enforces for the endpoint: its authorization metadata combined, or the
    // fallback policy when it carries none.
    private static async Task<AuthorizationPolicy?> EffectivePolicyAsync(
        IList<object> metadata, IServiceProvider services) {
        var authorizeData = metadata.OfType<IAuthorizeData>().ToList();
        var policies = metadata.OfType<AuthorizationPolicy>().ToList();
        var requirements = metadata.OfType<IAuthorizationRequirementData>().ToList();
        if (services.GetService<IAuthorizationPolicyProvider>() is not { } provider) {
            if (authorizeData.Count == 0 && policies.Count == 0 && requirements.Count == 0)
                return null;

            // Without AddAuthorization no policy name resolves; the schemes the metadata names still say who may call.
            var builder = new AuthorizationPolicyBuilder(
                [.. authorizeData.SelectMany(static data => Split(data.AuthenticationSchemes)),
                    .. policies.SelectMany(static policy => policy.AuthenticationSchemes)]);
            return builder.RequireAuthenticatedUser().Build();
        }

        var combined = await AuthorizationPolicy.CombineAsync(provider, authorizeData, policies).ConfigureAwait(false);
        if (combined is null && requirements.Count > 0)
            combined = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();

        return combined ?? await provider.GetFallbackPolicyAsync().ConfigureAwait(false);
    }

    private static IEnumerable<string> Split(string? schemes) {
        return schemes?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
    }

    private async Task<OpenApiSecurityScheme?> DescribeAsync(string scheme, IServiceProvider services) {
        if (services.GetServices<AuthenticationSchemeDescription>()
                .LastOrDefault(description => string.Equals(description.Scheme, scheme, StringComparison.Ordinal))
            is { } declared)
            return declared.Credential == ClientCredential.None ? null : ToOpenApi(declared, scheme);

        var handlerType = services.GetService<IAuthenticationSchemeProvider>() is { } provider
            ? (await provider.GetSchemeAsync(scheme).ConfigureAwait(false))?.HandlerType
            : null;
        if (handlerType is not null && typeof(CookieAuthenticationHandler).IsAssignableFrom(handlerType)) {
            var cookie = services.GetService<IOptionsMonitor<CookieAuthenticationOptions>>()?.Get(scheme).Cookie.Name
                         ?? CookieAuthenticationDefaults.CookiePrefix + scheme;
            return ToOpenApi(AuthenticationSchemeDescription.ApiKeyInCookie(scheme, cookie), scheme);
        }

        if (handlerType?.FullName == BearerTokenHandler)
            return ToOpenApi(AuthenticationSchemeDescription.Bearer(scheme), scheme);
        if (handlerType?.FullName == JwtBearerHandler)
            return ToOpenApi(AuthenticationSchemeDescription.Bearer(scheme, "JWT"), scheme);

        if (_reported.Add(scheme))
            logger.LogWarning(
                "The authentication scheme '{Scheme}' is left out of the OpenAPI document: register an "
                + "AuthenticationSchemeDescription for it that says how a client authenticates.", scheme);
        return null;
    }

    private OpenApiSecurityScheme? ToOpenApi(AuthenticationSchemeDescription description, string scheme) {
        var result = description.Credential switch {
            ClientCredential.Bearer => new OpenApiSecurityScheme {
                Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = description.BearerFormat
            },
            ClientCredential.Basic => new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "basic" },
            ClientCredential.ApiKeyInHeader when description.Name is { } name => ApiKey(name, ParameterLocation.Header),
            ClientCredential.ApiKeyInQuery when description.Name is { } name => ApiKey(name, ParameterLocation.Query),
            ClientCredential.ApiKeyInCookie when description.Name is { } name => ApiKey(name, ParameterLocation.Cookie),
            _ => null
        };
        if (result is null) {
            if (_reported.Add(scheme))
                logger.LogWarning(
                    "The authentication scheme '{Scheme}' is left out of the OpenAPI document: its description names "
                    + "no header, query parameter or cookie for its API key.", scheme);
            return null;
        }

        result.Description = description.Description;
        return result;
    }

    private static OpenApiSecurityScheme ApiKey(string name, ParameterLocation location) {
        return new OpenApiSecurityScheme { Type = SecuritySchemeType.ApiKey, Name = name, In = location };
    }

    // A component's key may hold letters, digits, '.', '-' and '_'; any other character of a scheme's name becomes '_'.
    private static string ComponentId(string scheme) {
        var id = new StringBuilder(scheme.Length);
        foreach (var c in scheme)
            id.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        return id.ToString();
    }
}
