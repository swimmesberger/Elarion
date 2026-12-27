namespace Elarion.Session;

/// <summary>
/// Adds one named section to the client-capability snapshot (<see cref="SessionResponse.Sections"/>). The
/// framework owns the snapshot's fixed shape — user, modules, flags, variants — and this is the seam for the
/// application-specific bootstrap data a frontend would otherwise fetch with a second round trip: the current
/// tenant, branding, a server clock, an onboarding state.
/// </summary>
/// <remarks>
/// <para>
/// Register with <c>AddElarionClientSnapshotContributor&lt;TContributor, TSection&gt;()</c>. Contributors are resolved per request, so
/// a contributor may inject scoped services (the current user, a <c>DbContext</c>). Returning
/// <see langword="null"/> omits the section entirely rather than emitting a null value, so a section can be
/// conditional on the caller without the frontend having to distinguish "absent" from "null".
/// </para>
/// <para>
/// A contributor is the application's code, which runs once the session endpoint admitted its caller: a handler that
/// is no operation, which it sends through <c>IHandlerSender</c>, runs, and an operation it sends that way is not asked
/// who may call (ADR-0246). Decide what the caller may see in the contributor
/// itself, from the current user, as the rest of the snapshot does.
/// </para>
/// <para>
/// <b>A section is a read-only UX projection, never an enforcement surface.</b> It carries exactly what the
/// application chose to name and nothing more — the same leak-safety rule the rest of the snapshot follows. The
/// real gate on every operation is still the handler's <c>[RequirePermission]</c>/<c>[FeatureGate]</c>.
/// </para>
/// <para>
/// The payload is serialized polymorphically from its runtime type, so that type <b>must</b> be reachable through
/// a source-generated <c>JsonSerializerContext</c> — pass the contributor's own context to the registration
/// (<c>AddElarionClientSnapshotContributor&lt;TContributor, TSection&gt;(MyContext.Default)</c>) and the snapshot stays AOT-safe with
/// no reflection fallback.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed record TenantSection {
///     public required string Name { get; init; }
///     public required string Theme { get; init; }
/// }
///
/// [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
/// [JsonSerializable(typeof(TenantSection))]
/// public sealed partial class TenantSectionJsonContext : JsonSerializerContext;
///
/// public sealed class TenantSectionContributor(ITenantContext tenant, ITenantDirectory directory)
///     : IClientSnapshotContributor&lt;TenantSection&gt; {
///     public static string SectionName => "tenant";
///
///     public async ValueTask&lt;TenantSection?&gt; GetSectionAsync(CancellationToken ct) {
///         if (tenant.TenantId is not { } id) return null;
///         var info = await directory.FindAsync(id, ct);   // app-owned lookup; ITenantContext only carries the id
///         return info is null ? null : new TenantSection { Name = info.Name, Theme = info.Theme };
///     }
/// }
///
/// // Program.cs
/// builder.Services.AddElarionClientSnapshotContributor&lt;TenantSectionContributor, TenantSection&gt;(
///     TenantSectionJsonContext.Default);
/// </code>
/// </example>
/// <typeparam name="TSection">
/// The section's payload. The exported schema describes it, and the generated client types <c>getSection</c> with it.
/// </typeparam>
public interface IClientSnapshotContributor<TSection> where TSection : class {
    /// <summary>
    /// The wire key this contributor writes under <c>sections</c>. Compared ordinally and unique across the registered
    /// contributors: the frontend reads a section by its name, so registering a second contributor for a name throws.
    /// It is static, so the schema export learns it without running a contributor.
    /// </summary>
    static abstract string SectionName { get; }

    /// <summary>
    /// Produces the section payload for the current request, or <see langword="null"/> to omit the section.
    /// </summary>
    ValueTask<TSection?> GetSectionAsync(CancellationToken ct);
}
