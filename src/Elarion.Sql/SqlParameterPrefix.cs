using System.ComponentModel;
using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// Whether a parameter's name carries its <c>@</c> on a command. The generated binders and <see cref="SqlStatement"/>
/// ask it once per command; application code never does.
/// </summary>
/// <remarks>
/// Microsoft.Data.Sqlite looks a bare name up as written and, when the text says <c>@name</c>, again with each prefix
/// it knows: a string and its UTF-8 bytes per parameter on every execution. A name that carries the <c>@</c> is found
/// on the first lookup. Npgsql is the opposite: it strips a prefix, which allocates, so a command of any provider but
/// Microsoft.Data.Sqlite keeps the bare name.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class SqlParameterPrefix {
    /// <summary>Whether <paramref name="command"/> binds parameters named with their <c>@</c>.</summary>
    /// <param name="command">The command the parameters are added to.</param>
    public static bool Applies(DbCommand command) {
        ArgumentNullException.ThrowIfNull(command);
        return SqlProviderDetection.IsSqlite(command);
    }
}
