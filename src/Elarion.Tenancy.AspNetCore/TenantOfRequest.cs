using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Elarion.Tenancy.AspNetCore;

/// <summary>
/// Reads the tenant a request names, or <see langword="null"/> when it names none. It says where the request wants to go, not that the
/// caller may: a signed-in caller of another tenant is treated as not signed in there.
/// </summary>
/// <param name="context">The request, which is not authenticated yet.</param>
public delegate string? TenantRequestReader(HttpContext context);

/// <summary>The usual places where a request names its tenant.</summary>
public static class TenantOfRequest {
    /// <summary>The header of <see cref="Header"/>, unless another one is named.</summary>
    public const string DefaultHeader = "Elarion-Tenant";

    /// <summary>
    /// The first label of the host name below <paramref name="domain"/>: <c>acme</c> for <c>acme.example.com</c>. A request to the domain
    /// itself, to another host or to a deeper one names none. <paramref name="notTenants"/> are the names below the domain that are the
    /// application's, such as <c>www</c> or the one its operators use.
    /// </summary>
    /// <param name="domain">The domain, such as <c>example.com</c>.</param>
    /// <param name="notTenants">Names below it that are no tenant.</param>
    public static TenantRequestReader Subdomain(string domain, params string[] notTenants) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        var suffix = "." + domain.Trim('.');
        var others = new HashSet<string>(notTenants, StringComparer.OrdinalIgnoreCase);
        return context => {
            var host = context.Request.Host.Host;
            if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return null;

            var name = host[..^suffix.Length];
            return name.Length == 0 || name.Contains('.') || others.Contains(name) ? null : name.ToLowerInvariant();
        };
    }

    /// <summary>
    /// A value of the route, such as <c>tenant</c> in <c>/t/{tenant}/orders</c>. The request must be routed before
    /// <c>UseElarionTenants</c>, as it is in a <c>WebApplication</c>.
    /// </summary>
    /// <param name="name">The route value's name.</param>
    public static TenantRequestReader RouteValue(string name = "tenant") {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return context => context.GetRouteValue(name) as string is { Length: > 0 } value ? value : null;
    }

    /// <summary>
    /// A header of the request. It is how the people who run the whole application pick a tenant for a call, from a page or a script of
    /// their own.
    /// </summary>
    /// <param name="name">The header's name.</param>
    public static TenantRequestReader Header(string name = DefaultHeader) {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return context => context.Request.Headers[name] is [{ Length: > 0 } value] ? value : null;
    }

    /// <summary>The first of <paramref name="readers"/> that finds one.</summary>
    /// <param name="readers">The readers, in order.</param>
    public static TenantRequestReader FirstOf(params TenantRequestReader[] readers) {
        ArgumentNullException.ThrowIfNull(readers);
        return context => {
            foreach (var reader in readers)
                if (reader(context) is { } tenant)
                    return tenant;

            return null;
        };
    }
}
