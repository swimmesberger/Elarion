using AwesomeAssertions;
using Elarion.Sql;
using Microsoft.Data.Sqlite;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The rewrite of an Npgsql command's named parameters to positional ones, which Npgsql sends without parsing the text.
/// No server: the rewrite only changes the command's text and parameters.
/// </summary>
public sealed class SqlPositionalParametersTests {
    private static NpgsqlCommand Command(string text, params string[] names) {
        var command = new NpgsqlCommand(text);
        foreach (var name in names) command.Parameters.Add(new NpgsqlParameter(name, name + "-value"));
        return command;
    }

    private static IEnumerable<string> Names(NpgsqlCommand command) {
        return command.Parameters.Select(parameter => parameter.ParameterName);
    }

    private static IEnumerable<object?> Values(NpgsqlCommand command) {
        return command.Parameters.Select(parameter => parameter.Value);
    }

    [Fact]
    public void Apply_NumbersEachNameByFirstAppearance_AndPutsTheParametersInThatOrder() {
        using var command = Command(
            "UPDATE orders SET note = @note, quantity = @quantity WHERE id = @id AND version = @version RETURNING version",
            "id", "version", "note", "quantity");

        SqlPositionalParameters.Apply(command).Should().Be(SqlPositionalOutcome.Reordered);

        command.CommandText.Should().Be(
            "UPDATE orders SET note = $1, quantity = $2 WHERE id = $3 AND version = $4 RETURNING version");
        Names(command).Should().AllBe("");
        Values(command).Should().Equal("note-value", "quantity-value", "id-value", "version-value");
    }

    [Fact]
    public void Apply_GivesANameUsedTwiceOneNumber_AndMatchesNamesAsNpgsqlDoes() {
        using var command = Command("SELECT * FROM t WHERE a = @Key OR b = @key", "@key");

        SqlPositionalParameters.Apply(command);

        command.CommandText.Should().Be("SELECT * FROM t WHERE a = $1 OR b = $1");
        command.Parameters.Should().ContainSingle();
    }

    [Fact]
    public void Apply_LeavesStringsQuotedNamesCommentsAndOperatorsAsWritten() {
        const string text = """
                            SELECT 'it''s @a', E'\'@a', "@a", $$ @a $$, $tag$ @a $tag$, tags @> @a, x@a -- @a
                            /* @a /* @a */ @a */ FROM t WHERE id = @a
                            """;
        using var command = Command(text, "a");

        SqlPositionalParameters.Apply(command);

        command.CommandText.Should().Be("""
                                        SELECT 'it''s @a', E'\'@a', "@a", $$ @a $$, $tag$ @a $tag$, tags @> $1, x@a -- @a
                                        /* @a /* @a */ @a */ FROM t WHERE id = $1
                                        """);
    }

    [Theory]
    [InlineData("SELECT @a; SELECT @c", "a,c")] // two statements
    [InlineData("SELECT 1, @b", "a")] // no placeholder of any parameter
    [InlineData("SELECT $1, @a", "a")] // numbers the text already uses
    [InlineData("SELECT @a, @A", "a,A")] // two parameters of one name
    public void Apply_LeavesACommandNamedWhenItCannotBePositional(string text, string names) {
        using var command = Command(text, names.Split(','));

        SqlPositionalParameters.Apply(command).Should().Be(SqlPositionalOutcome.LeftNamed);

        command.CommandText.Should().Be(text);
        Names(command).Should().Equal(names.Split(','));
    }

    [Fact]
    public void Apply_DropsAParameterTheTextNeverNames_WithoutReorderingTheOthers() {
        // A tenant-scoped update binds the row's tenant column for its stamp to check; the text compares the current
        // tenant, which the stamp binds last.
        using var command = Command(
            "UPDATE drop_t SET a = @a WHERE id = @id AND version = @version AND tenant_id = @elarion_tenant",
            "a", "id", "version", "tenant_id", "elarion_tenant");

        SqlPositionalParameters.Apply(command).Should().Be(SqlPositionalOutcome.Rewritten);

        command.CommandText.Should().Be("UPDATE drop_t SET a = $1 WHERE id = $2 AND version = $3 AND tenant_id = $4");
        Values(command).Should().Equal("a-value", "id-value", "version-value", "elarion_tenant-value");
    }

    [Fact]
    public void Apply_LeavesNamed_AParameterOfANameTheTextHadNoParameterFor() {
        // The first command leaves @b as written; a later one that binds b was not what the cached form was built for.
        using var first = Command("SELECT @a, @b FROM unbound_t", "a");
        SqlPositionalParameters.Apply(first).Should().Be(SqlPositionalOutcome.Rewritten);
        first.CommandText.Should().Be("SELECT $1, @b FROM unbound_t");

        using var second = Command("SELECT @a, @b FROM unbound_t", "a", "b");

        SqlPositionalParameters.Apply(second).Should().Be(SqlPositionalOutcome.LeftNamed);
        second.CommandText.Should().Be("SELECT @a, @b FROM unbound_t");
        Names(second).Should().Equal("a", "b");
    }

    [Fact]
    public void Apply_DoesNotHoldAFailureOfOneCommandsParametersAgainstItsText() {
        using var twice = Command("SELECT @x FROM pinned_t", "x", "X");
        SqlPositionalParameters.Apply(twice).Should().Be(SqlPositionalOutcome.LeftNamed);

        using var once = Command("SELECT @x FROM pinned_t", "x");

        SqlPositionalParameters.Apply(once).Should().Be(SqlPositionalOutcome.Rewritten);
        once.CommandText.Should().Be("SELECT $1 FROM pinned_t");
    }

    [Fact]
    public void Apply_StartsTheCacheOverWhenItIsFull_InsteadOfLeavingNewTextsNamed() {
        for (var i = 0; i < 5000; i++) {
            using var filler = Command($"SELECT @a FROM filler_{i}", "a");
            SqlPositionalParameters.Apply(filler);
        }

        using var command = Command("SELECT @a FROM after_the_fill", "a");

        SqlPositionalParameters.Apply(command).Should().Be(SqlPositionalOutcome.Rewritten);
        command.CommandText.Should().Be("SELECT $1 FROM after_the_fill");
    }

    [Fact]
    public void Apply_RewritesACommandExecutedAgainWithNewNamedParameters() {
        // A statement per row binds the next row's named parameters to the command that already holds $n.
        using var command = Command("INSERT INTO t (a, b) VALUES (@a, @b)", "b", "a");
        SqlPositionalParameters.Apply(command);
        command.Parameters.Clear();
        command.Parameters.Add(new NpgsqlParameter("b", 2));
        command.Parameters.Add(new NpgsqlParameter("a", 1));

        SqlPositionalParameters.Apply(command);

        command.CommandText.Should().Be("INSERT INTO t (a, b) VALUES ($1, $2)");
        Values(command).Should().Equal(1, 2);
        Names(command).Should().AllBe("");
    }

    [Fact]
    public void Apply_LeavesPositionalAndOtherProvidersCommandsAlone() {
        using var positional = new NpgsqlCommand("SELECT $1");
        positional.Parameters.Add(new NpgsqlParameter { Value = 1 });
        using var sqlite = new SqliteCommand("SELECT @a");
        sqlite.Parameters.AddWithValue("@a", 1);

        SqlPositionalParameters.Apply(positional);
        SqlPositionalParameters.Apply(sqlite);

        positional.CommandText.Should().Be("SELECT $1");
        sqlite.CommandText.Should().Be("SELECT @a");
        sqlite.Parameters[0].ParameterName.Should().Be("@a");
    }

    [Fact]
    public void Apply_ToAnInterpolatedStatement_NumbersItsValues() {
        var statement = new SqlStatement($"SELECT * FROM t WHERE a = {1} AND b IN {new[] { 2, 3 }}");
        using var command = new NpgsqlCommand();
        statement.ApplyTo(command);

        SqlPositionalParameters.Apply(command);

        command.CommandText.Should().Be("SELECT * FROM t WHERE a = $1 AND b IN ($2, $3)");
        Values(command).Should().Equal(1, 2, 3);
        statement.Text.Should().Be("SELECT * FROM t WHERE a = @p0 AND b IN (@p1, @p2)");
    }

    [Fact]
    public void CreateCommandToRun_BindsAnInterpolatedStatementPositionally_WithoutTheTextCache() {
        var statement = new SqlStatement($"SELECT * FROM to_run WHERE a = {1} AND b IN {new[] { 2, 3 }}");
        using var connection = new NpgsqlConnection();

        using var command = (NpgsqlCommand)statement.CreateCommandToRun(connection);

        command.CommandText.Should().Be("SELECT * FROM to_run WHERE a = $1 AND b IN ($2, $3)");
        Names(command).Should().AllBe("");
        Values(command).Should().Equal(1, 2, 3);
        SqlPositionalParameters.Apply(command).Should().Be(SqlPositionalOutcome.AlreadyPositional);
    }

    [Fact]
    public void CreateCommandToRun_ShowsListenersTheNamedText() {
        var statement = new SqlStatement($"SELECT * FROM listened_to WHERE a = {1}");
        using var connection = new NpgsqlConnection();
        var listener = new TextListener();

        NpgsqlCommand command;
        using (SqlCommandListeners.Add(listener)) command = (NpgsqlCommand)statement.CreateCommandToRun(connection);

        using (command) {
            listener.Texts.Should().Contain("SELECT * FROM listened_to WHERE a = @p0");
            command.CommandText.Should().Be("SELECT * FROM listened_to WHERE a = $1");
            Names(command).Should().AllBe("");
        }
    }

    [Fact]
    public void CreateCommandToRun_OnSqlite_BindsTheNamedText() {
        var statement = new SqlStatement($"SELECT {1} AS a");
        using var connection = new SqliteConnection("Data Source=:memory:");

        using var command = statement.CreateCommandToRun(connection);

        command.CommandText.Should().Be("SELECT @p0 AS a");
        command.Parameters[0].ParameterName.Should().Be("@p0");
    }

    private sealed class TextListener : ISqlCommandListener {
        public System.Collections.Concurrent.ConcurrentBag<string> Texts { get; } = [];

        public void OnCommand(System.Data.Common.DbCommand command) {
            Texts.Add(command.CommandText);
        }
    }
}
