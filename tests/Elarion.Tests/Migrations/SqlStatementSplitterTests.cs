using AwesomeAssertions;
using Elarion.Sql.PostgreSql;
using Xunit;

namespace Elarion.Tests.Migrations;

public sealed class SqlStatementSplitterTests {
    [Fact]
    public void SplitsOnTopLevelSemicolons() {
        var statements = SqlStatementSplitter.Split("CREATE TABLE a (id int);\nCREATE TABLE b (id int);\n");
        statements.Should().Equal("CREATE TABLE a (id int)", "CREATE TABLE b (id int)");
    }

    [Fact]
    public void KeepsTrailingStatementWithoutSemicolon() {
        SqlStatementSplitter.Split("SELECT 1").Should().Equal("SELECT 1");
    }

    [Fact]
    public void IgnoresSemicolonsInStringsCommentsAndQuotedIdentifiers() {
        var sql = """
                  INSERT INTO t (a, b) VALUES ('x;y', E'a\';b');
                  -- a comment; with a semicolon
                  /* block; comment /* nested; */ still; */
                  UPDATE "wei;rd" SET a = 'it''s;fine';
                  """;
        var statements = SqlStatementSplitter.Split(sql);
        statements.Should().HaveCount(2);
        statements[0].Should().StartWith("INSERT INTO t");
        statements[1].Should().EndWith("'it''s;fine'");
    }

    [Fact]
    public void IgnoresSemicolonsInDollarQuotedBodies() {
        var sql = """
                  CREATE FUNCTION f() RETURNS void AS $body$
                  BEGIN
                      PERFORM 1;
                      PERFORM 2;
                  END;
                  $body$ LANGUAGE plpgsql;
                  SELECT f();
                  """;
        var statements = SqlStatementSplitter.Split(sql);
        statements.Should().HaveCount(2);
        statements[0].Should().Contain("PERFORM 2;");
        statements[1].Should().Be("SELECT f()");
    }

    [Fact]
    public void SkipsCommentOnlyAndEmptyChunks() {
        var sql = """
                  -- leading comment
                  SELECT 1;
                  ;
                  -- trailing comment only
                  """;
        SqlStatementSplitter.Split(sql).Should().HaveCount(1);
    }

    [Fact]
    public void DollarParameterIsNotADollarQuote() {
        SqlStatementSplitter.Split("SELECT $1; SELECT $2").Should().HaveCount(2);
    }

    [Fact]
    public void DollarInsideAnIdentifierIsNotADollarQuote() {
        // x$$ is a legal PostgreSQL identifier; the semicolon after it must still split.
        SqlStatementSplitter.Split("SELECT x$$ FROM t; SELECT 1").Should().HaveCount(2);
    }

    // Spec 0106, FR-010 and FR-014: what may run again and what waits without a limit is read from the statement's own
    // words, not from a comment, a string, a quoted name or a function body.
    [Theory]
    [InlineData("create unique index concurrently i on t (a)", true, true)]
    [InlineData("REINDEX INDEX CONCURRENTLY i", true, true)]
    [InlineData("ALTER TABLE t ADD a int -- not CONCURRENTLY", false, false)]
    [InlineData("/* CONCURRENTLY */ ALTER TABLE t ADD a int", false, false)]
    [InlineData("COMMENT ON TABLE t IS 'built CONCURRENTLY'", false, false)]
    [InlineData("ALTER TABLE \"CONCURRENTLY\" ADD a int", false, false)]
    [InlineData("ALTER TABLE t ADD concurrently_built int", false, false)]
    [InlineData("-- why\nCALL backfill()", false, true)]
    [InlineData("DO $$ BEGIN END $$", false, true)]
    [InlineData("INSERT INTO t SELECT 1 ON CONFLICT DO NOTHING", false, false)]
    public void Read_SaysWhichStatementIsConcurrentAndWhichMayLeaveAPart(string sql, bool concurrent, bool mayLeavePart) {
        var statement = SqlStatementSplitter.Read(sql).Should().ContainSingle().Which;

        statement.IsConcurrent.Should().Be(concurrent);
        statement.MayLeavePart.Should().Be(mayLeavePart);
    }

    [Theory]
    [InlineData("SET lock_timeout = '1s'", true, true)]
    [InlineData("set session LOCK_TIMEOUT to 0", true, true)]
    [InlineData("SET LOCAL lock_timeout = '1s'", true, false)]
    [InlineData("SET statement_timeout = 0", true, false)]
    [InlineData("UPDATE t SET lock_timeout = 1", false, false)]
    public void Read_SaysWhichStatementSetsTheSessionsLockTimeout(string sql, bool isSet, bool setsLockTimeout) {
        var statement = SqlStatementSplitter.Read(sql).Should().ContainSingle().Which;

        statement.IsSet.Should().Be(isSet);
        statement.SetsSessionLockTimeout.Should().Be(setsLockTimeout);
    }
}
