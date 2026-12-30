namespace Elarion.Abstractions.Stores;

/// <summary>
/// Says that the job of this handler is work of the whole application (ADR-0224, ADR-0327): it is kept and runs in the
/// application's own store, once, wherever it was enqueued. Stands beside <c>[Job]</c>, on a <c>[NoTransaction]</c> handler.
/// </summary>
/// <remarks>
/// <para>
/// A host with one database has only that store, and the attribute changes nothing there. In a host with several stores a job
/// without it belongs to the store it was enqueued in, and its schedule runs once in each of them. With it, the job and its
/// schedule are in the application's own store and run there once, whatever the state of any other one.
/// </para>
/// <para>
/// The SQL session of such a job is the application's own store and stays there. What is in another store is reached in a scope
/// of that store, which <c>ITenantLoop</c> hands out in a host with a store per tenant.
/// </para>
/// <para>
/// Such a job has no transaction to run in, so its handler must declare <c>[NoTransaction]</c>, and a crash starts it again; the
/// attribute on a handler without <c>[Job]</c> or on one that runs in a transaction is the build error <c>ELTEN002</c>. An enqueue
/// of it inside an open unit of work of another store throws: the job would be written to another database than the unit of work's.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Job("prices.recalculateAll")]
/// [OwnStore]
/// [NoTransaction]
/// public sealed class RecalculateAll(…) : IHandler&lt;RecalculateAll.Command, Result&lt;Unit&gt;&gt; { … }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class OwnStoreAttribute : Attribute;
