using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The entries <c>db dump</c> reads in the text <c>pg_dump</c> wrote and the ones it removes from it. The commands are
/// tested on a real database (<see cref="PostgreSqlSchemaCommandTests"/>).
/// </summary>
public sealed class PostgreSqlDumpFilterTests {
    private const string Head = "SET row_security = off;\n\n";
    private const string End = "--\n-- PostgreSQL database dump complete\n--\n\n\\unrestrict key\n\n";
    private const string TableSettings = "SET default_tablespace = '';\n\nSET default_table_access_method = columnar;\n\n";

    [Fact]
    public void AScriptsObjects_AreItsEntries_WithoutTheExtensions() {
        var script = Head + Entry("citext", "EXTENSION", "CREATE EXTENSION IF NOT EXISTS citext WITH SCHEMA public;", schema: "-")
                          + Entry("billing", "SCHEMA", "CREATE SCHEMA billing;", schema: "-")
                          + Entry("place(integer, text)", "FUNCTION", "CREATE FUNCTION public.place(integer, text) RETURNS integer;")
                          + TableSettings + Entry("Order Lines", "TABLE", "CREATE TABLE billing.\"Order Lines\" ();", schema: "billing")
                          + Entry("Order Lines tr", "TRIGGER", "CREATE TRIGGER tr;", schema: "billing") + End;

        PostgreSqlMigrationDatabaseTools.ObjectsOf(script).Should().Equal(
            new SchemaObject("SCHEMA", new SchemaObjectName(null, "billing")),
            new SchemaObject("FUNCTION", new SchemaObjectName("public", "place(integer, text)")),
            new SchemaObject("TABLE", new SchemaObjectName("billing", "Order Lines")),
            new SchemaObject("TRIGGER", new SchemaObjectName("billing", "Order Lines tr")));
    }

    [Fact]
    public void AnExcludedObject_Goes_AndItsOverloadStays_WithItsComment() {
        var place = Entry("place()", "FUNCTION", "CREATE FUNCTION public.place() RETURNS trigger\n    AS $$ BEGIN\n\nEND $$;");
        var placeComment = Entry("FUNCTION place()", "COMMENT", "COMMENT ON FUNCTION public.place() IS 'the store''s';");
        var overload = Entry("place(integer)", "FUNCTION", "CREATE FUNCTION public.place(integer) RETURNS integer;");
        var overloadComment = Entry("FUNCTION place(integer)", "COMMENT", "COMMENT ON FUNCTION public.place(integer) IS 'own';");

        Filter(Head + place + placeComment + overload + overloadComment + End,
                new SchemaObject("FUNCTION", new SchemaObjectName("public", "place()")),
                new SchemaObject("COMMENT", new SchemaObjectName("public", "FUNCTION place()")))
            .Should().Be(Head + overload + overloadComment + End);
    }

    [Fact]
    public void TheSettingsBeforeTheNextEntry_Stay_WhenTheEntryBeforeThemGoes() {
        var type = Entry("mood", "TYPE", "CREATE TYPE public.mood AS ENUM (\n    'fine'\n);");
        var table = Entry("orders", "TABLE", "CREATE TABLE public.orders (\n    id bigint\n);");

        Filter(Head + type + TableSettings + table + End, new SchemaObject("TYPE", new SchemaObjectName("public", "mood")))
            .Should().Be(Head + TableSettings + table + End);
    }

    [Fact]
    public void TheEndOfTheDump_Stays_WhenTheLastEntryGoes() {
        var own = Entry("numbers", "SEQUENCE", "CREATE SEQUENCE public.numbers;");
        var stores = Entry("order_seq", "SEQUENCE", "CREATE SEQUENCE public.order_seq;");

        Filter(Head + own + stores + End, new SchemaObject("SEQUENCE", new SchemaObjectName("public", "order_seq")))
            .Should().Be(Head + own + End);
    }

    [Fact]
    public void AnObjectOfTheSameName_Stays_WhenItsKindOrItsSchemaIsAnother() {
        var script = Head + Entry("place", "TYPE", "CREATE TYPE public.place AS ENUM ();")
                          + Entry("place", "SEQUENCE", "CREATE SEQUENCE own.place;", schema: "own") + End;

        Filter(script, new SchemaObject("SEQUENCE", new SchemaObjectName("public", "place"))).Should().Be(script);
    }

    [Fact]
    public void ASchemaIsInNoSchema_AndWhatItHoldsIsAnEntryOfItsOwn() {
        var schema = Entry("reporting", "SCHEMA", "CREATE SCHEMA reporting;", schema: "-");
        var table = Entry("totals", "TABLE", "CREATE TABLE reporting.totals (\n    day date\n);", schema: "reporting");

        Filter(Head + schema + table + End, new SchemaObject("SCHEMA", new SchemaObjectName(null, "reporting"))).Should().Be(Head + table + End);
    }

    private static string Filter(string script, params SchemaObject[] excluded) {
        return PostgreSqlMigrationDatabaseTools.WithoutObjects(script, excluded);
    }

    private static string Entry(string name, string kind, string sql, string schema = "public") {
        return $"--\n-- Name: {name}; Type: {kind}; Schema: {schema}; Owner: -\n--\n\n{sql}\n\n\n";
    }
}
