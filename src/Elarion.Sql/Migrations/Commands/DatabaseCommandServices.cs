using System.ComponentModel;

namespace Elarion.Migrations;

/// <summary>
/// Marks the services a database command builds (<c>db migrate</c>, <c>db seed</c>, <c>db reset</c>,
/// <c>db drop-stream</c> and the others): they run the command and do not serve. A provider that reads it acts as on a
/// host that serves nothing: on PostgreSQL a host that runs as a module adds no start-up role to these connections, so a
/// command connects as the login throughout, a code step, required data and a seed with a session of their own included
/// (spec 0089, FR-014).
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class DatabaseCommandServices {
    /// <summary>The one registration.</summary>
    public static readonly DatabaseCommandServices Instance = new();

    private DatabaseCommandServices() {
    }
}
