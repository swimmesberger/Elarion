using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The entries <c>db dump</c> removes from the text <c>pg_dump</c> wrote. That the names match what <c>pg_dump</c> writes
/// is tested on a real database (<see cref="PostgreSqlSchemaCommandTests"/>).
/// </summary>
public sealed class PostgreSqlDumpFilterTests {
    private const string Head = "SET row_security = off;\n\n";
    private const string End = "--\n-- PostgreSQL database dump complete\n--\n\n\\unrestrict key\n\n";
    private const string TableSettings = "SET default_tablespace = '';\n\nSET default_table_access_method = columnar;\n\n";

    [Fact]
    public void AnExcludedObject_GoesWithItsComment_AndItsOverloadStays() {
        var place = Entry("place()", "FUNCTION", "CREATE FUNCTION public.place() RETURNS trigger\n    AS $$ BEGIN\n\nEND $$;");
        var placeComment = Entry("FUNCTION place()", "COMMENT", "COMMENT ON FUNCTION public.place() IS 'the store''s';");
        var overload = Entry("place(integer)", "FUNCTION", "CREATE FUNCTION public.place(integer) RETURNS integer;");
        var overloadComment = Entry("FUNCTION place(integer)", "COMMENT", "COMMENT ON FUNCTION public.place(integer) IS 'own';");

        Filter(Head + place + placeComment + overload + overloadComment + End, new("FUNCTION", new("public", "place()")))
            .Should().Be(Head + overload + overloadComment + End);
    }

    [Fact]
    public void TheSettingsBeforeTheNextEntry_Stay_WhenTheEntryBeforeThemGoes() {
        var type = Entry("mood", "TYPE", "CREATE TYPE public.mood AS ENUM (\n    'fine'\n);");
        var table = Entry("orders", "TABLE", "CREATE TABLE public.orders (\n    id bigint\n);");

        Filter(Head + type + TableSettings + table + End, new("TYPE", new("public", "mood")))
            .Should().Be(Head + TableSettings + table + End);
    }

    [Fact]
    public void TheEndOfTheDump_Stays_WhenTheLastEntryGoes() {
        var own = Entry("numbers", "SEQUENCE", "CREATE SEQUENCE public.numbers;");
        var stores = Entry("order_seq", "SEQUENCE", "CREATE SEQUENCE public.order_seq;");

        Filter(Head + own + stores + End, new("SEQUENCE", new("public", "order_seq"))).Should().Be(Head + own + End);
    }

    [Fact]
    public void AnObjectOfTheSameName_Stays_WhenItsKindOrItsSchemaIsAnother() {
        var script = Head + Entry("place", "TYPE", "CREATE TYPE public.place AS ENUM ();")
                          + Entry("place", "SEQUENCE", "CREATE SEQUENCE own.place;", schema: "own") + End;

        Filter(script, new("SEQUENCE", new("public", "place"))).Should().Be(script);
    }

    [Fact]
    public void ASchemaIsInNoSchema_AndWhatItHoldsIsAnEntryOfItsOwn() {
        var schema = Entry("reporting", "SCHEMA", "CREATE SCHEMA reporting;", schema: "-");
        var table = Entry("totals", "TABLE", "CREATE TABLE reporting.totals (\n    day date\n);", schema: "reporting");

        Filter(Head + schema + table + End, new("SCHEMA", new(null, "reporting"))).Should().Be(Head + table + End);
    }

    private static string Filter(string script, SchemaObject excluded) {
        return PostgreSqlMigrationDatabaseTools.WithoutObjects(script, [excluded]);
    }

    private static string Entry(string name, string kind, string sql, string schema = "public") {
        return $"--\n-- Name: {name}; Type: {kind}; Schema: {schema}; Owner: -\n--\n\n{sql}\n\n\n";
    }
}
