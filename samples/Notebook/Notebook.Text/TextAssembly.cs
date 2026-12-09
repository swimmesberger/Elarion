using Elarion.Abstractions.Serialization;

// The generator writes Notebook.Text.ElarionSharedJsonMetadata, the JSON metadata of every public type of this assembly
// (they lie under no module), and announces it with [assembly: SharedJsonContext]. The Pages and the Comments module both
// reach RichText; each leaves the types of this assembly out of its own generated metadata and contributes the shared
// class instead, so the canonical options hold one description of them (ADR-0180).
[assembly: SharedJsonMetadata]
