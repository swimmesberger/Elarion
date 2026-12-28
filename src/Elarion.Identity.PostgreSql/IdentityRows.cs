using System.Text.Json.Serialization;
using Elarion.Sql;
using Microsoft.AspNetCore.Identity;

namespace Elarion.Identity.PostgreSql;

// What the stores and directories read besides the application's own records. Projections: their statements name the
// table, whose name is the host's choice, so no generated statement of these records is ever used.

/// <summary>A claim of a user or a role.</summary>
[SqlRecord]
internal sealed partial record ClaimRow {
    public string? ClaimType { get; init; }

    public string? ClaimValue { get; init; }
}

/// <summary>An external login of a user.</summary>
[SqlRecord]
internal sealed partial record LoginRow {
    public required string LoginProvider { get; init; }

    public required string ProviderKey { get; init; }

    public string? ProviderDisplayName { get; init; }
}

/// <summary>A passkey: the credential's id, and what Identity keeps about it as JSON.</summary>
[SqlRecord]
internal sealed partial record PasskeyRow {
    public required byte[] CredentialId { get; init; }

    public required string Data { get; init; }
}

/// <summary>A user or role by its id's text and its display name.</summary>
[SqlRecord]
internal sealed partial record NamedRow {
    public required string Id { get; init; }

    public string? Name { get; init; }
}

/// <summary>A user in a role, both by their ids' text.</summary>
[SqlRecord]
internal sealed partial record MembershipRow {
    public required string UserId { get; init; }

    public required string RoleId { get; init; }
}

/// <summary>
/// The JSON of a passkey's <c>data</c> column. It is the format EF Core stores <see cref="IdentityPasskeyData"/> in, member
/// names as declared, whatever the application configured for its own JSON: a table the EF Core stores wrote is read, and
/// the reverse. So this is a storage format of its own, and not the canonical JSON of the framework.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.Unspecified)]
[JsonSerializable(typeof(IdentityPasskeyData))]
internal sealed partial class PasskeyJsonContext : JsonSerializerContext;
