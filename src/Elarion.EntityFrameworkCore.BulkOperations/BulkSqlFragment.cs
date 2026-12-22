using System.Text;
using Microsoft.EntityFrameworkCore.Storage;

namespace Elarion.EntityFrameworkCore.BulkOperations;

/// <summary>
/// A value a statement sends as a parameter, never as text: the model value and the type mapping that types it
/// and converts it to the provider value (FR-020).
/// </summary>
internal sealed record BulkParameter(RelationalTypeMapping Mapping, object? Value);

/// <summary>
/// A piece of SQL with parameter slots: text, a parameter, text, … . The statement that embeds it numbers the
/// parameters, so one fragment fits a statement whatever parameters come before it.
/// </summary>
internal sealed class BulkSqlFragment {
    private readonly string[] _text;

    private BulkSqlFragment(string[] text, BulkParameter[] parameters) {
        _text = text;
        Parameters = parameters;
    }

    /// <summary>The parameters, in the order their slots appear.</summary>
    public IReadOnlyList<BulkParameter> Parameters { get; }

    public static BulkSqlFragment Text(string text) {
        return new BulkSqlFragment([text], []);
    }

    public static BulkSqlFragment Parameter(BulkParameter parameter) {
        return new BulkSqlFragment(["", ""], [parameter]);
    }

    /// <summary>Appends the fragment, asking <paramref name="placeholder"/> for the text of each parameter slot.</summary>
    public void AppendTo(StringBuilder sql, Func<BulkParameter, string> placeholder) {
        sql.Append(_text[0]);
        for (var i = 0; i < Parameters.Count; i++) sql.Append(placeholder(Parameters[i])).Append(_text[i + 1]);
    }

    /// <summary>Builds a fragment of text and parameter slots in order.</summary>
    internal sealed class Builder {
        private readonly List<string> _text = [];
        private readonly List<BulkParameter> _parameters = [];
        private readonly StringBuilder _current = new();

        public Builder Append(string text) {
            _current.Append(text);
            return this;
        }

        public Builder Append(BulkParameter parameter) {
            _text.Add(_current.ToString());
            _current.Clear();
            _parameters.Add(parameter);
            return this;
        }

        public BulkSqlFragment Build() {
            return new BulkSqlFragment([.. _text, _current.ToString()], [.. _parameters]);
        }
    }
}

/// <summary>One column an update assigns, and the SQL of its value.</summary>
internal sealed record BulkUpdateAssignment {
    /// <summary>The store column name (undelimited).</summary>
    public required string Column { get; init; }

    /// <summary>
    /// The value: <c>EXCLUDED."column"</c> for the incoming value, a parameter for a constant, or the translation of
    /// a <c>(stored, incoming) =&gt; value</c> lambda.
    /// </summary>
    public required BulkSqlFragment Value { get; init; }
}
