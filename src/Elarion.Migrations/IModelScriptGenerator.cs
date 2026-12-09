namespace Elarion.Migrations;

/// <summary>
/// Writes the script that creates the schema of a model the application registers, for
/// <c>migration add &lt;name&gt; --from-dbcontext &lt;context&gt;</c> (ADR-0188): how an application whose schema an
/// EF Core <c>DbContext</c> created with <c>EnsureCreated</c> starts a migration stream. The migration plan knows no
/// model; <c>Elarion.Migrations.EntityFrameworkCore</c> registers the generator for EF Core's <c>DbContext</c>.
/// </summary>
/// <remarks>
/// The command looks for the model among the service types of the application's registrations, resolves it from a scope
/// of a provider built from them, and asks the generator that answers <see cref="CanGenerate"/> for its script. Nothing
/// connects to a database.
/// </remarks>
public interface IModelScriptGenerator {
    /// <summary>Whether <paramref name="modelType"/>, a service type of the application, is a model this generator
    /// writes the create script of.</summary>
    /// <param name="modelType">A service type the application registers.</param>
    bool CanGenerate(Type modelType);

    /// <summary>The script that creates the schema of <paramref name="model"/>, as its database provider writes it.</summary>
    /// <param name="model">An instance of a type <see cref="CanGenerate"/> accepted, resolved from the application's
    /// services.</param>
    string GenerateCreateScript(object model);
}
