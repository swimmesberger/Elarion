using System.ComponentModel;

namespace Elarion.Sql;

/// <summary>
/// The fixed-text statements of the loaded assemblies (ADR-0159): every statement the SQL generator found whose text
/// is known at build time, passed straight to a query or execute method of the SQL tier. An assembly that holds a
/// PostgreSQL schema snapshot registers its statements when it is loaded; <c>db snapshot</c> describes them against
/// the throwaway database and records their parameter and column types in the snapshot, which the generator reads to
/// check them.
/// </summary>
/// <remarks>
/// An assembly is registered when the runtime loads it, so the statements of an assembly the application has not
/// touched by the time a command runs are missing; the host's registrations load the assemblies of its modules.
/// </remarks>
public static class SqlDescribedStatements {
    private static readonly Lock Gate = new();
    private static volatile string[] _statements = [];

    /// <summary>The registered statement texts, with <c>@p0, @p1, …</c> placeholders, sorted and distinct.</summary>
    public static IReadOnlyList<string> All => _statements;

    /// <summary>Registers an assembly's statements. Called by the generated module initializer, not by application code.</summary>
    /// <param name="statements">The statement texts.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Register(params string[] statements) {
        ArgumentNullException.ThrowIfNull(statements);
        lock (Gate)
            _statements = [.. _statements.Concat(statements).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }
}
