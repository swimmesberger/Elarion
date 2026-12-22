using System.Data.Common;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Elarion.EntityFrameworkCore.BulkOperations;

/// <summary>
/// The context's command pipeline, through which a call sends every statement but its binary <c>COPY</c> (FR-035).
/// A statement becomes an EF Core relational command, built by the context's
/// <see cref="IRelationalCommandBuilderFactory"/> and run on its <see cref="IRelationalConnection"/> with the context
/// and its <see cref="IRelationalCommandDiagnosticsLogger"/>: the application's command interceptors run before it,
/// its command logging and diagnostics show it, and it takes the context's command timeout and current transaction.
/// </summary>
/// <remarks>
/// The parameters stay the provider's own typed <see cref="NpgsqlParameter"/>s, positional and unnamed, addressed
/// as <c>$1</c>, <c>$2</c>, … in the order the statement added them. Nothing goes through the execution strategy:
/// a statement runs once, as the rest of the call does.
/// </remarks>
internal sealed class BulkCommandPipeline {
    private readonly IRelationalCommandBuilderFactory _builders;
    private readonly RelationalCommandParameterObject _parameters;

    public BulkCommandPipeline(DbContext context) {
        _builders = context.GetService<IRelationalCommandBuilderFactory>();
        Connection = context.GetService<IRelationalConnection>();
        var detailedErrors = context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()
            ?.DetailedErrorsEnabled ?? false;
        _parameters = new RelationalCommandParameterObject(Connection, null, null, context,
            context.GetService<IRelationalCommandDiagnosticsLogger>(), detailedErrors, CommandSource.ExecuteSqlRaw);
    }

    /// <summary>The context's connection, whose transaction and command timeout the commands take.</summary>
    public IRelationalConnection Connection { get; }

    /// <summary>The provider connection, for the binary import, which EF Core has no command for.</summary>
    public NpgsqlConnection DbConnection => (NpgsqlConnection)Connection.DbConnection;

    public Task<int> ExecuteNonQueryAsync(BulkStatement statement, CancellationToken cancellationToken) {
        return Build(statement).ExecuteNonQueryAsync(_parameters, cancellationToken);
    }

    public Task<object?> ExecuteScalarAsync(BulkStatement statement, CancellationToken cancellationToken) {
        return Build(statement).ExecuteScalarAsync(_parameters, cancellationToken);
    }

    /// <summary>
    /// Runs a statement that answers rows, such as one with <c>RETURNING</c>. The reader owns the command: disposing
    /// it disposes the command and gives the connection back as EF Core's own readers do.
    /// </summary>
    public Task<RelationalDataReader> ExecuteReaderAsync(BulkStatement statement, CancellationToken cancellationToken) {
        return Build(statement).ExecuteReaderAsync(_parameters, cancellationToken);
    }

    private IRelationalCommand Build(BulkStatement statement) {
        var builder = _builders.Create().Append(statement.Text);
        for (var i = 0; i < statement.Parameters.Count; i++)
            builder.AddParameter(new PositionalParameter("$" + (i + 1), statement.Parameters[i]));
        return builder.Build();
    }

    // EF Core's raw parameter (AddRawParameter) skips a parameter whose name the command already holds, and every
    // positional parameter has the empty name, so it would keep the first one only. This one adds the provider's
    // parameter as it is. It is not cloned, as EF Core's is for a command it may run again: a statement is built
    // and run once, and EF Core clears the command's parameters after the run.
    private sealed class PositionalParameter(string invariantName, DbParameter parameter) : IRelationalParameter {
        public string InvariantName => invariantName;

        public void AddDbParameter(DbCommand command, object? value) {
            command.Parameters.Add(parameter);
        }

        public void AddDbParameter(DbCommand command, IReadOnlyDictionary<string, object?>? parameterValues) {
            command.Parameters.Add(parameter);
        }
    }
}

/// <summary>
/// The text and the parameters of one statement for <see cref="BulkCommandPipeline"/>. A parameter is positional:
/// <see cref="AddParameter(DbParameter)"/> answers its placeholder, <c>$n</c> for the n-th parameter added, so the
/// statement numbers its parameters in the order its text names them.
/// </summary>
internal sealed class BulkStatement(string start = "") {
    // Only its CreateParameter is called, which is stateless: RelationalTypeMapping.CreateParameter asks a command
    // for the provider's parameter type and adds the parameter to nothing.
    private static readonly NpgsqlCommand ParameterFactory = new();

    private readonly StringBuilder _text = new(start);
    private readonly List<DbParameter> _parameters = [];

    public string Text => _text.ToString();

    public IReadOnlyList<DbParameter> Parameters => _parameters;

    public BulkStatement Append(string text) {
        _text.Append(text);
        return this;
    }

    /// <summary>Appends a fragment, its parameter slots becoming the statement's next parameters.</summary>
    public BulkStatement Append(BulkSqlFragment fragment) {
        fragment.AppendTo(_text, AddParameter);
        return this;
    }

    /// <summary>Adds a provider parameter, unnamed, and answers its placeholder.</summary>
    public string AddParameter(DbParameter parameter) {
        _parameters.Add(parameter);
        return "$" + _parameters.Count;
    }

    /// <summary>
    /// Adds a value as a parameter of its type mapping, which converts it to the provider value and types the
    /// parameter (FR-020), and answers its placeholder.
    /// </summary>
    public string AddParameter(BulkParameter parameter) {
        return AddParameter(parameter.Mapping.CreateParameter(ParameterFactory, "", parameter.Value));
    }
}
