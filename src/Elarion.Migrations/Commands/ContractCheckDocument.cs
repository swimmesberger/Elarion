using System.Text.Json.Serialization;

namespace Elarion.Migrations;

/// <summary>What <c>contracts check</c> found, the document of <c>--json</c>.</summary>
internal sealed record ContractCheckDocument {
    /// <summary>Whether this build can read everything it still has to: the exit code is 0 then, and 1 otherwise.</summary>
    public required bool Ok { get; init; }

    public required IReadOnlyList<ContractCheckStore> Stores { get; init; }

    /// <summary>The kinds whose store cannot be asked.</summary>
    public required IReadOnlyList<string> NotRead { get; init; }

    /// <summary>The tenants with a store that are not active. Their stores may be behind this build, so they are not asked.</summary>
    public required IReadOnlyList<string> TenantsNotAsked { get; init; }

    /// <summary>
    /// The former names nothing is stored under; <see langword="null"/> when not every store was read, since another one may still
    /// use a name.
    /// </summary>
    public IReadOnlyList<ContractCheckFormerName>? UnusedFormerNames { get; init; }
}

/// <summary>Which database a part of the document is about.</summary>
internal enum ContractCheckStoreKind {
    /// <summary>The one database of the host.</summary>
    Database,

    /// <summary>The application's own store, where each tenant has a store.</summary>
    Application,

    /// <summary>The store of a tenant.</summary>
    Tenant
}

/// <summary>What one database holds.</summary>
internal sealed record ContractCheckStore {
    public required ContractCheckStoreKind Kind { get; init; }

    public string? TenantId { get; init; }

    /// <summary>Why a part of it could not be asked.</summary>
    public string? Problem { get; init; }

    /// <summary>Every name something is stored under.</summary>
    public required IReadOnlyList<ContractCheckRows> Contracts { get; init; }

    [JsonIgnore]
    public bool Ok => Problem is null && Contracts.All(static contract => contract.Ok);
}

/// <summary>What is stored under one name.</summary>
internal sealed record ContractCheckRows {
    public required string Kind { get; init; }

    public required string Name { get; init; }

    /// <summary>Whether this build has the name, as a present or a former one.</summary>
    public required bool Known { get; init; }

    /// <summary>The present name, when <see cref="Name"/> is a former one.</summary>
    public string? PresentName { get; init; }

    /// <summary>The rows a build still has to read.</summary>
    public required long Open { get; init; }

    /// <summary>The rows that are only history.</summary>
    public required long Ended { get; init; }

    public required IReadOnlyList<ContractCheckFailure> Failures { get; init; }

    [JsonIgnore]
    public bool Ok => Failures.Count == 0 && (Known || Open == 0);
}

/// <summary>Rows of a name that this build cannot read, or go on with, for the same reason.</summary>
internal sealed record ContractCheckFailure {
    /// <summary>A sentence without anything of the content.</summary>
    public required string Problem { get; init; }

    public required long Rows { get; init; }

    /// <summary>The first of them, by id or key.</summary>
    public required IReadOnlyList<string> Examples { get; init; }
}

/// <summary>A former name of a contract.</summary>
internal sealed record ContractCheckFormerName {
    public required string Kind { get; init; }

    public required string Name { get; init; }

    public required string PresentName { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    WriteIndented = true)]
[JsonSerializable(typeof(ContractCheckDocument))]
internal sealed partial class ContractCheckJsonContext : JsonSerializerContext;
