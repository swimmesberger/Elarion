using Elarion.Abstractions.Stores;
using Elarion.MultiTenancy;
using Elarion.Sql.Tenancy;
using Elarion.Tenancy.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

// The registration and the middleware live in the namespaces of the types they extend (ADR-0189).
#pragma warning disable IDE0130
namespace Microsoft.Extensions.DependencyInjection {
    /// <summary>Registers how a request names its tenant (ADR-0327).</summary>
    public static class ElarionTenantRequestServiceCollectionExtensions {
        /// <summary>
        /// Finds the tenant of a request with <paramref name="reader"/> before the caller is authenticated, and binds each sign-in to the
        /// tenant it was made in. Beside <c>UseTenantStores</c>, with <c>app.UseElarionTenants()</c>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// In a request that names a tenant, the account that signs in, the pages for everybody and the operations work in that tenant's
        /// store. A caller who signed in to another tenant is not signed in there. Whoever holds
        /// <c>TenancyPermissions.WholeApplication</c> and is in no tenant works in the one the request names.
        /// </para>
        /// <para>
        /// In a request that names none, the tenant is that of the caller's claim, as without this call.
        /// </para>
        /// <para>
        /// A caller who is authenticated another way than by a sign-in of this application (a token of an identity provider, an API token)
        /// needs the tenant's claim in the principal.
        /// </para>
        /// </remarks>
        /// <param name="services">The services.</param>
        /// <param name="reader">Where the request says it: one of <see cref="TenantOfRequest"/>, or a function of the application.</param>
        /// <returns>The services, for chaining.</returns>
        /// <example>
        /// <code>
        /// builder.Services.AddElarionTenantOfRequest(TenantOfRequest.FirstOf(
        ///     TenantOfRequest.Subdomain("example.com", "www", "operate"),
        ///     TenantOfRequest.Header()));
        ///
        /// app.UseElarionTenants();
        /// app.UseAuthentication();
        /// </code>
        /// </example>
        public static IServiceCollection AddElarionTenantOfRequest(this IServiceCollection services, TenantRequestReader reader) {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(reader);
            if (services.Any(static service => service.ServiceType == typeof(TenantRequestReader)))
                throw new InvalidOperationException(
                    "How a request names its tenant is registered once; combine several places with TenantOfRequest.FirstOf.");

            services.AddSingleton(reader);
            // The service that is there is kept inside, so a later AddAuthentication changes nothing.
            services.AddAuthentication();
            var inner = services.Last(static service => service.ServiceType == typeof(IAuthenticationService) && !service.IsKeyedService);
            services.Remove(inner);
            services.Add(new ServiceDescriptor(typeof(IAuthenticationService), provider => new TenantAuthenticationService(
                Create(provider, inner), provider.GetRequiredService<StoreClaim>(),
                provider.GetRequiredService<ChosenTenant>()), ServiceLifetime.Scoped));
            return services;
        }

        private static IAuthenticationService Create(IServiceProvider provider, ServiceDescriptor descriptor) {
            return (IAuthenticationService)(descriptor.ImplementationInstance
                                            ?? descriptor.ImplementationFactory?.Invoke(provider)
                                            ?? ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!));
        }
    }
}

namespace Microsoft.AspNetCore.Builder {
    /// <summary>Puts the tenant of a request into the pipeline (ADR-0327).</summary>
    public static class ElarionTenantApplicationBuilderExtensions {
        /// <summary>
        /// Enters the tenant that the request names, for everything after it: before <c>UseAuthentication</c> and <c>UseElarion</c>. A request
        /// that names a tenant the application does not have is answered with <c>404</c>, and one of a tenant that is suspended or being
        /// migrated with <c>503</c> and <c>Retry-After</c>.
        /// </summary>
        /// <param name="app">The application.</param>
        /// <returns>The application, for chaining.</returns>
        /// <exception cref="InvalidOperationException"><c>AddElarionTenantOfRequest</c> was not called.</exception>
        public static IApplicationBuilder UseElarionTenants(this IApplicationBuilder app) {
            ArgumentNullException.ThrowIfNull(app);
            if (app.ApplicationServices.GetService<TenantRequestReader>() is null)
                throw new InvalidOperationException(
                    "UseElarionTenants needs to know how a request names its tenant: call builder.Services.AddElarionTenantOfRequest first.");

            return app.Use(static (HttpContext context, RequestDelegate next) => {
                var tenant = RequestTenant.Of(context);
                if (tenant.Id is null || tenant.Service == TenantService.Served) return next(context);
                if (tenant.Service == TenantService.Unknown) {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                }

                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.Headers.RetryAfter = "60";
                return Task.CompletedTask;
            });
        }
    }
}
#pragma warning restore IDE0130
