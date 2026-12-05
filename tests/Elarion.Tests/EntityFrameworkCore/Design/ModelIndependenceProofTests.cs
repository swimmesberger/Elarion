using AwesomeAssertions;
using Elarion.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace Elarion.Tests.EntityFrameworkCore.Design;

/// <summary>
/// <see cref="ModelIndependenceProof"/>: a Designer file may lose its entities only when the SQL of its own
/// migration's <c>Up</c> and of the next migration's <c>Down</c> is the same without them. No database is
/// involved; SQL is generated and compared.
/// </summary>
public sealed class ModelIndependenceProofTests {
    [Fact]
    public void WhyEntitiesAreNeeded_IsNullWhenEveryOperationStatesItsTypes() {
        using var context = Sqlite();

        Why(context, "20260101000100_CreateItems", "20260101000200_CreateNotes").Should().BeNull();
        Why(context, "20260101000500_Marker", "20260101000600_SecondMarker").Should().BeNull();
    }

    [Fact]
    public void WhyEntitiesAreNeeded_NamesADataOperationWithoutColumnTypesInTheMigrationsOwnUp() {
        using var context = Sqlite();

        Why(context, "20260101000400_SeedItems", "20260101000500_Marker")
            .Should().StartWith("SeedItems.Up cannot be generated without them");
    }

    [Fact]
    public void WhyEntitiesAreNeeded_NamesADataOperationWithoutColumnTypesInTheNextMigrationsDown() {
        using var context = Sqlite();

        Why(context, "20260101000300_AddNoteText", "20260101000400_SeedItems")
            .Should().StartWith("SeedItems.Down cannot be generated without them");
    }

    [Fact]
    public void WhyEntitiesAreNeeded_NamesAnOperationTheProviderRebuildsFromTheModel() {
        using var context = Sqlite();

        // SQLite drops a column by rebuilding the table from the model the Down is generated against.
        Why(context, "20260101000200_CreateNotes", "20260101000300_AddNoteText")
            .Should().StartWith("AddNoteText.Down");
    }

    [Fact]
    public void WhyEntitiesAreNeeded_IsNullForAnAlteredColumnOnPostgreSqlBecauseTheModelsAnnotationsStay() {
        using var context = PostgreSql();

        // Npgsql compares the old and the new store type only when the model states its product version, and
        // writes ALTER COLUMN … TYPE unconditionally when it does not. The annotation is not an entity, so it
        // stays, and so does the SQL.
        Why(context, "20260201000100_CreateItems", "20260201000200_WidenName").Should().BeNull();
        Why(context, "20260201000200_WidenName", "20260201000300_SeedItems").Should().BeNull();
    }

    [Fact]
    public void WhyEntitiesAreNeeded_FindsADifferenceNoOperationStates() {
        using var context = PostgreSql();

        // The insert states its column types, so it does not fail without the entity. Npgsql still reads the
        // model: it moves the identity column's sequence past the seeded rows, and only knows the column from
        // the entity.
        Why(context, "20260201000300_SeedItems", "20260201000400_Marker")
            .Should().Be("SeedPostgreSqlItems.Up generates different SQL without them");
    }

    private static string? Why(DbContext context, string migration, string next) {
        var assembly = context.GetService<IMigrationsAssembly>();
        var proof = new ModelIndependenceProof(
            assembly,
            context.GetService<IMigrationsSqlGenerator>(),
            context.GetService<IModelRuntimeInitializer>(),
            context.GetService<IDatabaseProvider>().Name);
        return proof.WhyEntitiesAreNeeded(assembly.Migrations[migration], assembly.Migrations[next]);
    }

    private static ProofSqliteContext Sqlite()
        => new(new DbContextOptionsBuilder<ProofSqliteContext>().UseSqlite("Data Source=:memory:").Options);

    // Generating SQL opens no connection; the connection string only selects the provider.
    private static ProofPostgreSqlContext PostgreSql()
        => new(new DbContextOptionsBuilder<ProofPostgreSqlContext>().UseNpgsql("Host=unused").Options);

    public sealed class ProofSqliteContext(DbContextOptions<ProofSqliteContext> options) : DbContext(options);

    public sealed class ProofPostgreSqlContext(DbContextOptions<ProofPostgreSqlContext> options) : DbContext(options);

    private static void SqliteModel(ModelBuilder modelBuilder, bool notes = true, bool noteText = true) {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.15");

        modelBuilder.Entity("Item", b => {
            b.Property<int>("Id").HasColumnType("INTEGER").HasColumnName("id");
            b.Property<string>("Name").IsRequired().HasColumnType("TEXT").HasColumnName("name");
            b.HasKey("Id");
            b.ToTable("items");
        });

        if (!notes)
            return;

        modelBuilder.Entity("Note", b => {
            b.Property<int>("Id").HasColumnType("INTEGER").HasColumnName("id");
            if (noteText)
                b.Property<string>("Text").HasColumnType("TEXT").HasColumnName("text");
            b.HasKey("Id");
            b.ToTable("notes");
        });
    }

    [DbContext(typeof(ProofSqliteContext))]
    [Migration("20260101000100_CreateItems")]
    public sealed class CreateItems : Migration {
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.CreateTable(
                "items",
                table => new {
                    id = table.Column<int>(type: "INTEGER", nullable: false),
                    name = table.Column<string>(type: "TEXT", nullable: false),
                },
                constraints: table => table.PrimaryKey("PK_items", x => x.id));

        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("items");

        protected override void BuildTargetModel(ModelBuilder modelBuilder) => SqliteModel(modelBuilder, notes: false);
    }

    [DbContext(typeof(ProofSqliteContext))]
    [Migration("20260101000200_CreateNotes")]
    public sealed class CreateNotes : Migration {
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.CreateTable(
                "notes",
                table => new { id = table.Column<int>(type: "INTEGER", nullable: false) },
                constraints: table => table.PrimaryKey("PK_notes", x => x.id));

        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("notes");

        protected override void BuildTargetModel(ModelBuilder modelBuilder) => SqliteModel(modelBuilder, noteText: false);
    }

    [DbContext(typeof(ProofSqliteContext))]
    [Migration("20260101000300_AddNoteText")]
    public sealed class AddNoteText : Migration {
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.AddColumn<string>("text", "notes", type: "TEXT", nullable: true);

        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropColumn("text", "notes");

        protected override void BuildTargetModel(ModelBuilder modelBuilder) => SqliteModel(modelBuilder);
    }

    [DbContext(typeof(ProofSqliteContext))]
    [Migration("20260101000400_SeedItems")]
    public sealed class SeedItems : Migration {
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.InsertData("items", ["id", "name"], [1, "first"]);

        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DeleteData("items", "id", 1);

        protected override void BuildTargetModel(ModelBuilder modelBuilder) => SqliteModel(modelBuilder);
    }

    [DbContext(typeof(ProofSqliteContext))]
    [Migration("20260101000500_Marker")]
    public sealed class Marker : Migration {
        protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("SELECT 1;");

        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("SELECT 2;");

        protected override void BuildTargetModel(ModelBuilder modelBuilder) => SqliteModel(modelBuilder);
    }

    [DbContext(typeof(ProofSqliteContext))]
    [Migration("20260101000600_SecondMarker")]
    public sealed class SecondMarker : Migration {
        protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("SELECT 3;");

        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("SELECT 4;");

        protected override void BuildTargetModel(ModelBuilder modelBuilder) => SqliteModel(modelBuilder);
    }

    private static void PostgreSqlModel(ModelBuilder modelBuilder, string nameType) {
        modelBuilder
            .HasAnnotation("ProductVersion", "10.0.15")
            .HasAnnotation("Relational:MaxIdentifierLength", 63);

        NpgsqlModelBuilderExtensions.UseIdentityByDefaultColumns(modelBuilder);

        modelBuilder.Entity("Item", b => {
            b.Property<int>("Id").ValueGeneratedOnAdd().HasColumnType("integer").HasColumnName("id");
            NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<int>("Id"));
            b.Property<string>("Name").IsRequired().HasColumnType(nameType).HasColumnName("name");
            b.HasKey("Id");
            b.ToTable("items");
        });
    }

    [DbContext(typeof(ProofPostgreSqlContext))]
    [Migration("20260201000100_CreateItems")]
    public sealed class CreatePostgreSqlItems : Migration {
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.CreateTable(
                "items",
                table => new {
                    id = table.Column<int>(type: "integer", nullable: false),
                    name = table.Column<string>(type: "character varying(50)", nullable: false),
                },
                constraints: table => table.PrimaryKey("PK_items", x => x.id));

        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("items");

        protected override void BuildTargetModel(ModelBuilder modelBuilder)
            => PostgreSqlModel(modelBuilder, "character varying(50)");
    }

    [DbContext(typeof(ProofPostgreSqlContext))]
    [Migration("20260201000200_WidenName")]
    public sealed class WidenName : Migration {
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.AlterColumn<string>(
                "name", "items", type: "text", nullable: false,
                oldClrType: typeof(string), oldType: "character varying(50)");

        protected override void Down(MigrationBuilder migrationBuilder)
            => migrationBuilder.AlterColumn<string>(
                "name", "items", type: "character varying(50)", nullable: false,
                oldClrType: typeof(string), oldType: "text");

        protected override void BuildTargetModel(ModelBuilder modelBuilder) => PostgreSqlModel(modelBuilder, "text");
    }

    [DbContext(typeof(ProofPostgreSqlContext))]
    [Migration("20260201000300_SeedItems")]
    public sealed class SeedPostgreSqlItems : Migration {
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.InsertData("items", ["id", "name"], ["integer", "text"], [1, "first"]);

        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DELETE FROM items;");

        protected override void BuildTargetModel(ModelBuilder modelBuilder) => PostgreSqlModel(modelBuilder, "text");
    }

    [DbContext(typeof(ProofPostgreSqlContext))]
    [Migration("20260201000400_Marker")]
    public sealed class PostgreSqlMarker : Migration {
        protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("SELECT 1;");

        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("SELECT 2;");

        protected override void BuildTargetModel(ModelBuilder modelBuilder) => PostgreSqlModel(modelBuilder, "text");
    }
}
