using Elarion.Abstractions;
using Elarion.Sql;
using Microsoft.EntityFrameworkCore;

namespace Elarion.Benchmarks.SqlMapping.VersusEfCore;

// One schema, two models: the records the Elarion side writes (immutable [SqlRecord] records, as the SQL mapping page
// teaches) and the entities the EF Core side writes (mutable classes with navigations, as the EF Core docs teach).

/// <summary>The state of an order, stored by its name on both sides.</summary>
public enum CmpOrderStatus {
    Open,
    Shipped,
    Closed
}

/// <summary>The declared error of a taken e-mail address; both sides answer it.</summary>
[DeclaredError("customers.email_taken", ErrorKind.Conflict, Message = "The e-mail address is taken.")]
public sealed partial record CmpEmailTaken(string Email);

/// <summary>A customer: a key assigned in code and a unique e-mail address.</summary>
[SqlRecord("cmp_customers")]
[SqlUnique("ux_cmp_customers_email", typeof(CmpEmailTaken))]
public sealed partial record CmpCustomer {
    [SqlKey] public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required string Email { get; init; }
}

/// <summary>A product.</summary>
[SqlRecord("cmp_products")]
public sealed partial record CmpProduct {
    [SqlKey] public required Guid Id { get; init; }

    public required string Sku { get; init; }

    public required string Name { get; init; }

    public required decimal Price { get; init; }
}

/// <summary>An order: a key the database assigns, a numeric version, and a customer and a product.</summary>
[SqlRecord("cmp_orders")]
public sealed partial record CmpOrder {
    [SqlKey, SqlGenerated] public long Id { get; init; }

    public required Guid CustomerId { get; init; }

    public required Guid ProductId { get; init; }

    public required CmpOrderStatus Status { get; init; }

    public required int Quantity { get; init; }

    public required decimal Total { get; init; }

    public string? Note { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    [SqlVersion] public int Version { get; init; }
}

// The row record of the join, from its statement (ADR-0176). An application's `db snapshot` describes the statement and
// the generator writes these properties from the description. The benchmark project has no schema snapshot (one would
// have to describe every fixed-text statement of the whole project), so the record declares the properties the
// description gives, as the generator would write them; the mapper, and so the run time, is the same. The build's
// ELSQL064, the record waiting for its description, is expected here and is off in the project file.
/// <summary>An order with the names of its customer and product: a join of three tables.</summary>
[SqlRecord(FromStatement = nameof(Query))]
public sealed partial record CmpOrderSummary {
    public required long Id { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required decimal Total { get; init; }

    public required string CustomerName { get; init; }

    public required string ProductName { get; init; }

    /// <summary>The orders of one customer, with their customer's and product's names, in key order.</summary>
    public static SqlStatement Query(Guid customer) => new(
        $"""
         SELECT o.id, o.created_at, o.total, c.name AS customer_name, p.name AS product_name
         FROM {CmpOrder.Table} o
         JOIN {CmpCustomer.Table} c ON c.id = o.customer_id
         JOIN {CmpProduct.Table} p ON p.id = o.product_id
         WHERE o.customer_id = {customer}
         ORDER BY o.id
         """);
}
/// <summary>The EF Core entity of a customer.</summary>
public sealed class EfCustomer {
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public string Email { get; set; } = "";
}

/// <summary>The EF Core entity of a product.</summary>
public sealed class EfProduct {
    public Guid Id { get; set; }

    public string Sku { get; set; } = "";

    public string Name { get; set; } = "";

    public decimal Price { get; set; }
}

/// <summary>The EF Core entity of an order, with its navigations.</summary>
public sealed class EfOrder {
    public long Id { get; set; }

    public Guid CustomerId { get; set; }

    public EfCustomer? Customer { get; set; }

    public Guid ProductId { get; set; }

    public EfProduct? Product { get; set; }

    public CmpOrderStatus Status { get; set; }

    public int Quantity { get; set; }

    public decimal Total { get; set; }

    public string? Note { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>An application-managed concurrency token: the code that changes the order increments it.</summary>
    public int Version { get; set; }
}

/// <summary>The EF Core context over the comparison schema.</summary>
public sealed class SqlVersusEfCoreContext(DbContextOptions<SqlVersusEfCoreContext> options) : DbContext(options) {
    public DbSet<EfCustomer> Customers => Set<EfCustomer>();

    public DbSet<EfProduct> Products => Set<EfProduct>();

    public DbSet<EfOrder> Orders => Set<EfOrder>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<EfCustomer>(builder => {
            builder.ToTable("cmp_customers");
            builder.HasKey(customer => customer.Id);
            builder.Property(customer => customer.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(customer => customer.Name).HasColumnName("name");
            builder.Property(customer => customer.Email).HasColumnName("email");
            builder.HasIndex(customer => customer.Email).IsUnique().HasDatabaseName("ux_cmp_customers_email");
        });

        modelBuilder.Entity<EfProduct>(builder => {
            builder.ToTable("cmp_products");
            builder.HasKey(product => product.Id);
            builder.Property(product => product.Id).HasColumnName("id").ValueGeneratedNever();
            builder.Property(product => product.Sku).HasColumnName("sku");
            builder.Property(product => product.Name).HasColumnName("name");
            builder.Property(product => product.Price).HasColumnName("price").HasPrecision(18, 2);
        });

        modelBuilder.Entity<EfOrder>(builder => {
            builder.ToTable("cmp_orders");
            builder.HasKey(order => order.Id);
            builder.Property(order => order.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            builder.Property(order => order.CustomerId).HasColumnName("customer_id");
            builder.Property(order => order.ProductId).HasColumnName("product_id");
            builder.Property(order => order.Status).HasColumnName("status").HasConversion<string>();
            builder.Property(order => order.Quantity).HasColumnName("quantity");
            builder.Property(order => order.Total).HasColumnName("total").HasPrecision(18, 2);
            builder.Property(order => order.Note).HasColumnName("note");
            builder.Property(order => order.CreatedAt).HasColumnName("created_at");
            builder.Property(order => order.Version).HasColumnName("version").IsConcurrencyToken();
            builder.HasOne(order => order.Customer).WithMany().HasForeignKey(order => order.CustomerId);
            builder.HasOne(order => order.Product).WithMany().HasForeignKey(order => order.ProductId);
        });
    }
}
