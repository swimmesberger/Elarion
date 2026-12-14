using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Modules;
using Elarion.Sql;
using Acme.Module.Contract;

namespace Acme.Module;

/// <summary>
/// The TemplateModule module. Its contract lives in <c>Acme.Module.Contract</c>; this assembly holds the rest, and only
/// this class is public (ELMOD011): the host's bootstrapper calls it, and everything else registers through the
/// module's generated services class.
/// </summary>
/// <remarks>
/// The module owns the <c>template_module</c> schema, so its migrations are a stream of their own: the scripts in
/// <c>Migrations/</c> have their own version sequence and their own history,
/// <c>template_module.elarion_schema_history</c>. A host registers no script of the module; referencing it is enough.
/// <para>
/// Its scripts and its SQL are PostgreSQL's, and the module says so (<c>Database</c>): a host on SQLite refuses to start
/// before it migrates, naming the module. To run on a second database, move the SQL behind an <c>internal</c>
/// <c>[RequiredPort]</c> declared here and give each database a module part,
/// <c>[assembly: ModulePart("TemplateModule", Database = …)]</c>, that implements it and carries that database's scripts,
/// with <c>InternalsVisibleTo</c> for each part in this project (ADR-0209); the module then names no database itself.
/// </para>
/// </remarks>
[AppModule("TemplateModule", Schema = "template_module", Database = ElarionDatabaseKind.PostgreSql)]
public static partial class TemplateModuleModule;

/// <summary>A row of the module's <c>items</c> table, in the module's schema.</summary>
[SqlRecord("template_module.items")]
internal sealed partial record ItemRow {
    [SqlKey] [SqlGenerated] public long Id { get; init; }

    public required string Name { get; init; }

    public required string Owner { get; init; }

    public Item ToItem() => new(Id, Name, Owner);
}

/// <summary>
/// Adds an item for an owner the host's directory knows (the module's required port), if every rule other modules
/// contribute (the module's extension point) lets it.
/// </summary>
[Handler("templateModule.addItem")]
[HttpEndpoint("template-module/items")]
internal sealed class AddItem(ISqlSession db, IOwnerDirectory owners, IEnumerable<IItemRule> rules)
    : IHandler<AddItemCommand, Result<Item, OwnerUnknown>> {
    public async ValueTask<Result<Item, OwnerUnknown>> HandleAsync(AddItemCommand command, CancellationToken ct) {
        if (string.IsNullOrWhiteSpace(command.Name)) return AppError.Validation("An item needs a name.");

        if (!await owners.ExistsAsync(command.Owner, ct))
            return new OwnerUnknown(command.Owner);

        foreach (var rule in rules)
            if (rule.Refuse(command) is { } reason)
                return AppError.Validation(reason);

        var row = await db.InsertAsync(new ItemRow { Name = command.Name, Owner = command.Owner }, ct);
        return row.ToItem();
    }
}

/// <summary>Lists the items of an owner, oldest first.</summary>
[Handler("templateModule.listItems")]
[HttpEndpoint("template-module/items/{owner}")]
internal sealed class ListItems(ISqlSession db) : IHandler<ListItemsQuery, Result<ItemList>> {
    public async ValueTask<Result<ItemList>> HandleAsync(ListItemsQuery query, CancellationToken ct) {
        var rows = await db.QueryAsync<ItemRow>($"{ItemRow.Select} WHERE owner = {query.Owner} ORDER BY id", ct);
        return new ItemList(rows.ConvertAll(static row => row.ToItem()));
    }
}
