using Elarion.Sql;

namespace Elarion.Tests.SqlMapping;

/// <summary>A tenant-scoped record without a version, its tenant a <see cref="Guid"/> (spec 0042).</summary>
[SqlRecord("tenant_projects")]
[SqlTenantScoped]
public sealed partial record TenantProject {
    [SqlKey] public required Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public required string Name { get; init; }
}

/// <summary>A versioned tenant-scoped child of <see cref="TenantProject"/>.</summary>
[SqlRecord("tenant_tasks")]
[SqlTenantScoped]
public sealed partial record TenantTask {
    [SqlKey] public required Guid Id { get; init; }

    [SqlForeignKey(typeof(TenantProject))] public required Guid ProjectId { get; init; }

    public Guid TenantId { get; init; }

    public required string Title { get; init; }

    [SqlVersion] public int Version { get; init; }
}

/// <summary>A tenant-scoped record whose tenant column is a text named otherwise, keyed by a code every tenant shares.</summary>
[SqlRecord("tenant_labels")]
[SqlTenantScoped(Column = "workspace")]
public sealed partial record TenantLabel {
    [SqlKey] public required string Code { get; init; }

    public string Workspace { get; init; } = "";

    public required string Text { get; init; }
}
