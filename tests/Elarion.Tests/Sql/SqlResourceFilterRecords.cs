using Elarion.Abstractions.Authorization;
using Elarion.Sql;

namespace Elarion.Tests.SqlMapping;

/// <summary>A typed id, compared and shared as the <see cref="Guid"/> it stores.</summary>
public readonly record struct FilteredContactId(Guid Value) : ISqlConverter<FilteredContactId, Guid> {
    public static Guid ToProvider(FilteredContactId value) {
        return value.Value;
    }

    public static FilteredContactId FromProvider(Guid value) {
        return new FilteredContactId(value);
    }
}

/// <summary>The record of spec 0138: owned (or nobody's), of a tenant, shared, and in a group.</summary>
[SqlRecord("filtered_contacts")]
public sealed partial record FilteredContact {
    [SqlKey] public required FilteredContactId Id { get; init; }

    public Guid? OwnerId { get; init; }

    public required Guid TenantId { get; init; }

    public bool? Hidden { get; init; }

    public required string Name { get; init; }
}

/// <summary>Every part of a rule at once.</summary>
[SqlResourceFilter<FilteredContact>(
    OwnerProperty = nameof(FilteredContact.OwnerId),
    TenantProperty = nameof(FilteredContact.TenantId),
    Shared = true,
    BypassPermission = "contacts.manage",
    BypassRole = "Admin",
    Allow = [nameof(GroupMembers)],
    Require = [nameof(NotHidden)])]
public sealed partial class FilteredContactAccess {
    // The group table has columns named like the contact's, so a bare name would be captured.
    private static SqlStatement GroupMembers(SqlResourceRequest<FilteredContact> request) {
        return request.Operation == ResourceOperation.Read && request.TryGetUserId<Guid>(out var userId)
            ? new SqlStatement(
                $"""
                 EXISTS (SELECT 1 FROM filtered_contact_members m
                         WHERE m.contact_id = {request.Column(FilteredContact.SqlColumns.Id)} AND m.user_id = {userId})
                 """)
            : SqlRows.None;
    }

    // NULL for a contact without the flag, so that Denies has a NULL to answer for.
    private static SqlStatement NotHidden(SqlResourceRequest<FilteredContact> request) {
        return new SqlStatement($"{request.Column(FilteredContact.SqlColumns.Hidden)} = {false}");
    }
}

/// <summary>A record without sharing, which SQLite answers too.</summary>
[SqlRecord("filtered_notes")]
public sealed partial record FilteredNote {
    [SqlKey] public required long Id { get; init; }

    public required string OwnerId { get; init; }

    public required int TenantId { get; init; }
}

[SqlResourceFilter<FilteredNote>(
    OwnerProperty = nameof(FilteredNote.OwnerId), TenantProperty = nameof(FilteredNote.TenantId),
    TenantClaimType = "org", BypassRole = "Admin")]
public sealed partial class FilteredNoteAccess;

/// <summary>Scopes alone: every note of the tenant. Not the point check of the record.</summary>
[SqlResourceFilter<FilteredNote>(TenantProperty = nameof(FilteredNote.TenantId), Register = false)]
public sealed partial class FilteredNoteTenant;

/// <summary>A tenant-scoped record, whose tenant the session knows and the filter does not name.</summary>
[SqlRecord("filtered_documents")]
[SqlTenantScoped]
public sealed partial record FilteredDocument {
    [SqlKey] public required Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public required Guid OwnerId { get; init; }
}

[SqlResourceFilter<FilteredDocument>(OwnerProperty = nameof(FilteredDocument.OwnerId), BypassRole = "Admin")]
public sealed partial class FilteredDocumentAccess;
