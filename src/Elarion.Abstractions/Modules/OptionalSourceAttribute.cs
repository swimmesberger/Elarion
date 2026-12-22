namespace Elarion.Abstractions.Modules;

/// <summary>
/// Declares that this type reads the read surface of a module the application may not compose (ADR-0171): the reads of
/// that module made in this type are an optional dependency, not a required one. A handler with it is off, answering
/// the generic not-found a closed feature answers, while the named module is not composed; a module that is composed
/// but switched off keeps its tables, so the handler keeps reading its kept data.
/// </summary>
/// <remarks>
/// <para>
/// A composing module builds no database objects of its own on an optional source: a migration script of the module
/// that names a relation of it is an error (<c>ELMOD022</c>), because the script would fail on a database where the
/// source never existed. Views over required sources are allowed.
/// </para>
/// <para>
/// The composition is decided at build time and never changes at run time, so the gate is a fact of the host, not a
/// question a handler asks: put the reads that need the source into their own handler, and let the client show its
/// empty state when the operation is not there.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Operation("statistics.earnings")]
/// [OptionalSource("Payroll")]
/// internal sealed class Earnings(ISqlSession db) : IHandler&lt;Earnings.Query, Result&lt;IReadOnlyList&lt;EarningsRow&gt;&gt;&gt; { … }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class OptionalSourceAttribute(string module) : Attribute {
    /// <summary>The name of the module whose read surface the type reads, as its <c>[AppModule]</c> declares it.</summary>
    public string Module { get; } = module;
}
