using Elarion.Migrations;
using Elarion.Sql;

namespace Elarion.Tests.SqlMapping.Vectors;

/// <summary>A record with both of pgvector's types, and an ordinary array beside them (spec 0166).</summary>
[SqlRecord("embedded_notes")]
public sealed partial record EmbeddedNote {
    [SqlKey] public required Guid Id { get; init; }

    public required string Title { get; init; }

    [SqlColumn(TypeName = "vector")] public float[]? Embedding { get; init; }

    [SqlColumn(TypeName = "halfvec")] public float[]? Half { get; init; }

    public float[]? Plain { get; init; }

    [SqlVersion] public int Version { get; init; }
}

/// <summary>A record without a version, which is upserted.</summary>
[SqlRecord("embedded_words")]
public sealed partial record EmbeddedWord {
    [SqlKey] public required Guid Id { get; init; }

    [SqlColumn(TypeName = "vector")] public required float[] Embedding { get; init; }
}

/// <summary>A row of other types a migration creates.</summary>
[SqlRecord("typed_notes")]
public sealed partial record TypedNote {
    [SqlKey] public required Guid Id { get; init; }

    [SqlColumn(TypeName = "citext")] public required string Label { get; init; }

    [SqlColumn(TypeName = "note_mood")] public required NoteMood Mood { get; init; }
}

public enum NoteMood {
    Calm,
    Busy
}

/// <summary>The migration that creates the types and their tables in one run.</summary>
internal sealed class EmbeddedTables : ICodeMigration {
    public string Version => "1";

    public string Description => "Create the types and the tables";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return context.ExecuteSqlAsync(
            """
            CREATE EXTENSION IF NOT EXISTS vector;
            CREATE EXTENSION IF NOT EXISTS citext;
            CREATE TYPE note_mood AS ENUM ('Calm', 'Busy');
            CREATE TABLE embedded_notes (
                id uuid PRIMARY KEY, title text NOT NULL, embedding vector(3), half halfvec(3), plain real[], version int NOT NULL);
            CREATE TABLE embedded_words (id uuid PRIMARY KEY, embedding vector(3) NOT NULL);
            CREATE TABLE typed_notes (id uuid PRIMARY KEY, label citext NOT NULL, mood note_mood NOT NULL);
            """, cancellationToken);
    }
}
