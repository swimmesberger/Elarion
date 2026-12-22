namespace Elarion.Abstractions.MultiTenancy;

/// <summary>
/// Says that the job of this handler is work of the whole application and of no tenant (ADR-0224): it runs once, in no
/// tenant, whatever tenant it was enqueued in. Stands beside <c>[Job]</c>, on a <c>[NoTransaction]</c> handler.
/// </summary>
/// <remarks>
/// <para>
/// Without it a job belongs to the tenant it was enqueued in, and under a store per tenant a schedule runs once in each
/// tenant's store. With it, on a host with one database the job is stored without a tenant; under a store per tenant it
/// is kept with its schedule in the tenant catalog, the application's own store, and runs there once, whatever the state
/// of any tenant. <c>ITenantLoop</c> works inside it.
/// </para>
/// <para>
/// The SQL session of such a job is the application's own store (the tenant catalog under a store per tenant), and stays
/// there whatever tenant the code enters; a tenant's data is reached through <c>ITenantLoop</c>, whose scopes are on
/// that tenant's store.
/// </para>
/// <para>
/// Such a job has no transaction to run in, so its handler must declare <c>[NoTransaction]</c>, and a crash starts it
/// again; the attribute on a handler without <c>[Job]</c> or on one that runs in a transaction is the build error
/// <c>ELTEN002</c>. Under a store per tenant an enqueue of it inside an open unit of work of a tenant throws: the job
/// would be written to another database than the unit of work's.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Job("prices.recalculateAll")]
/// [AcrossTenants]
/// [NoTransaction]
/// public sealed class RecalculateAll(…) : IHandler&lt;RecalculateAll.Command, Result&lt;Unit&gt;&gt; { … }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class AcrossTenantsAttribute : Attribute;
