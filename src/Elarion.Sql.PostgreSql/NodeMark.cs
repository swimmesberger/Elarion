using System.Security.Cryptography;
using System.Text;
using Elarion.Coordination;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// What a node writes behind the application name of its connections, <c>elarion:{scope}:{node}</c>, so that another one finds it
/// in <c>pg_stat_activity</c> (ADR-0300, point 12). An operator sees there which connection is whose as well.
/// </summary>
internal static class NodeMark {
    private const string Start = "elarion:";

    // NAMEDATALEN - 1: PostgreSQL cuts what is longer, and the mark stands at the end.
    private const int MaxNameLength = 63;
    private const int MaxPlainScope = 20;

    /// <summary>What keeps two applications in one database apart, or <see langword="null"/>.</summary>
    public static string? ScopeOf(NodeHintsOptions options, string connectionString) {
        if (!string.IsNullOrWhiteSpace(options.Scope)) return options.Scope.Trim();

        var searchPath = new NpgsqlConnectionStringBuilder(connectionString).SearchPath;
        return string.IsNullOrWhiteSpace(searchPath) ? null : searchPath.Trim();
    }

    /// <summary>The options of the host, or the defaults where nobody registered them.</summary>
    public static NodeHintsOptions OptionsOf(IServiceProvider services) {
        return services.GetService<IOptions<NodeHintsOptions>>()?.Value ?? new NodeHintsOptions();
    }

    /// <summary>Puts the mark of a new node behind the application name of <paramref name="connection"/>.</summary>
    public static void Apply(NodeHintsOptions options, NpgsqlConnectionStringBuilder connection) {
        var mark = Of(ScopeOf(options, connection.ConnectionString)) + Guid.CreateVersion7().ToString("N")[^8..];
        // The server replaces what is not ASCII, by more characters than it had: do it here, where the length is counted.
        var own = string.Concat((connection.ApplicationName ?? string.Empty).Select(static c => char.IsAscii(c) ? c : '?')).Trim();
        var left = MaxNameLength - mark.Length - 1;
        if (own.Length > left) own = own[..left].TrimEnd();
        connection.ApplicationName = own.Length == 0 ? mark : own + " " + mark;
    }

    /// <summary>
    /// The mark in the application name of <paramref name="connectionString"/>, and the part of it that every node of the host
    /// shares; <see langword="null"/> for a data source that the application built itself.
    /// </summary>
    public static (string Mark, string Shared)? Find(string connectionString) {
        var name = new NpgsqlConnectionStringBuilder(connectionString).ApplicationName;
        var start = name?.LastIndexOf(Start, StringComparison.Ordinal) ?? -1;
        if (start < 0) return null;

        var mark = name![start..];
        return (mark, mark[..(mark.LastIndexOf(':') + 1)]);
    }

    /// <summary>A short text for <paramref name="text"/>, the same on every node.</summary>
    public static string Hash(string text) {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    private static string Of(string? scope) {
        var plain = scope is null || (scope.Length <= MaxPlainScope
                                      && scope.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'));
        return Start + (plain ? scope : Hash(scope!)) + ":";
    }
}
