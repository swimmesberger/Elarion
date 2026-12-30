using System.Diagnostics.CodeAnalysis;
using Elarion.Sql;

namespace Elarion.Journals;

/// <summary>The table names of one store of journals; the statements take them from here.</summary>
internal sealed class JournalTables {
    /// <summary>On one database, and in every store but the application's own.</summary>
    public static readonly JournalTables Default = new("elarion_journal");

    /// <summary>
    /// In the application's own store, where the host keeps stores apart. Other names, because the commands that build a
    /// throwaway database run every migration stream on one.
    /// </summary>
    public static readonly JournalTables Own = new("elarion_catalog_journal");

    [SuppressMessage("Elarion.Sql", "ELSQL042", Justification = "The prefix is one of the two constants above.")]
    private JournalTables(string prefix) {
        Journals = prefix + "s";
        Inbox = prefix + "_inbox";
        Entries = prefix + "_entries";
        Parts = prefix + "_parts";
        Consumers = prefix + "_consumers";
        Slices = prefix + "_slices";
        Workers = prefix + "_workers";
        J = SqlStatement.Verbatim(Journals);
        I = SqlStatement.Verbatim(Inbox);
        E = SqlStatement.Verbatim(Entries);
        P = SqlStatement.Verbatim(Parts);
        C = SqlStatement.Verbatim(Consumers);
        S = SqlStatement.Verbatim(Slices);
        W = SqlStatement.Verbatim(Workers);
    }

    public string Journals { get; }
    public string Inbox { get; }
    public string Entries { get; }
    public string Parts { get; }
    public string Consumers { get; }
    public string Slices { get; }
    public string Workers { get; }

    /// <summary>The journals: the last number and the part that takes the next entries.</summary>
    public SqlStatement J { get; }

    /// <summary>What was appended and has no number yet.</summary>
    public SqlStatement I { get; }

    /// <summary>The numbered entries.</summary>
    public SqlStatement E { get; }

    /// <summary>The parts the entries are kept and dropped in.</summary>
    public SqlStatement P { get; }

    /// <summary>The consumers.</summary>
    public SqlStatement C { get; }

    /// <summary>The slices of the consumers: their position and their worker.</summary>
    public SqlStatement S { get; }

    /// <summary>The workers and their leases.</summary>
    public SqlStatement W { get; }

    /// <summary>The partition of <paramref name="part"/>, on PostgreSQL.</summary>
    public string Partition(int part) {
        return $"{Entries}_p{part}";
    }
}
