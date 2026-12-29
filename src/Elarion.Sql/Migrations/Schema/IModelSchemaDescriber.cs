namespace Elarion.Migrations;

/// <summary>
/// Describes the tables a model the application registers maps, for the drift check of a model against the schema
/// snapshot (ADR-0192): after some tables moved to the SQL tier, an EF Core <c>DbContext</c> and the snapshot describe the
/// same tables, and <c>db status</c> and <c>db snapshot</c> compare the two. The migration plan knows no model;
/// <c>Elarion.Migrations.EntityFrameworkCore</c> registers the describer for EF Core's <c>DbContext</c>.
/// </summary>
/// <remarks>
/// The commands look for models among the service types of the application's registrations, resolve each from a scope of
/// a provider built from them, and compare what the describer that answers <see cref="CanDescribe"/> returns with the
/// snapshot (<see cref="SchemaDrift.CompareModel(SchemaSnapshot, SchemaSnapshot, string)"/>). Nothing connects to a database.
/// </remarks>
public interface IModelSchemaDescriber {
    /// <summary>Whether <paramref name="modelType"/>, a service type of the application, is a model this describer reads.</summary>
    /// <param name="modelType">A service type the application registers.</param>
    bool CanDescribe(Type modelType);

    /// <summary>
    /// The tables <paramref name="model"/> maps, as a <see cref="SchemaSnapshot"/> in the spelling of its database: the
    /// <see cref="SchemaSnapshot.Provider"/> (<c>postgresql</c>, <c>sqlite</c>), and each table's schema, name, columns
    /// with the type as the snapshot of that provider spells it and their nullability, primary key and unique keys.
    /// </summary>
    /// <param name="model">An instance of a type <see cref="CanDescribe"/> accepted, resolved from the application's
    /// services.</param>
    SchemaSnapshot Describe(object model);
}
