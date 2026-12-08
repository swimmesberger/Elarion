namespace Elarion.Abstractions.Modules;

/// <summary>
/// Declares schemas of the application's database that no module owns and that modules may name in their SQL
/// (ADR-0171): an extension's schema (<c>cron</c>, <c>partman</c>, <c>timescaledb_information</c>), or the
/// application's own schema when it is not <c>public</c>. The host's build reports a relation in a schema that no module
/// of the application owns (<c>ELMOD027</c>), since the statement would fail at run time; a schema declared here is not
/// reported.
/// </summary>
/// <remarks>
/// <para>
/// Put it on the host's assembly, or on the assembly of the module that relies on the schema, which carries it to every
/// application that composes the module. <c>public</c> and the system schemas (<c>pg_catalog</c>,
/// <c>information_schema</c>, <c>pg_*</c>) need no declaration.
/// </para>
/// <para>
/// Each name is compared with the schema as the build's SQL scan reads it: unquoted names folded to lower case, quoted
/// names as written. A schema a module owns stays that module's: declaring it here does not make its private relations
/// readable.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [assembly: ExternalSchema("cron", "partman")]
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
public sealed class ExternalSchemaAttribute(params string[] schemas) : Attribute {
    /// <summary>The schemas no module owns that modules may name.</summary>
    public IReadOnlyList<string> Schemas { get; } = schemas;
}
