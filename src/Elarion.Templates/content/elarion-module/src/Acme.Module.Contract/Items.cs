using Elarion.Abstractions;
using Elarion.Abstractions.Modules;

namespace Acme.Module.Contract;

/// <summary>An item the module keeps.</summary>
/// <param name="Id">The item's id.</param>
/// <param name="Name">What the item is called.</param>
/// <param name="Owner">Who owns it, as the host's <see cref="IOwnerDirectory"/> knows them.</param>
public sealed record Item(long Id, string Name, string Owner);

/// <summary>Adds an item (<c>POST /template-module/items</c>).</summary>
/// <param name="Name">What the item is called.</param>
/// <param name="Owner">Who owns it.</param>
public sealed record AddItemCommand(string Name, string Owner) : ICommand;

/// <summary>
/// The error of adding an item for an owner the host's directory does not know: a declared error, a case of the
/// handler's result, so the operation's contract and the generated client name it.
/// </summary>
/// <param name="Owner">The unknown owner.</param>
[DeclaredError("template_module.owner_unknown", ErrorKind.NotFound, Message = "Nobody of that name may own an item.")]
public sealed partial record OwnerUnknown(string Owner);

/// <summary>Lists the items of an owner (<c>GET /template-module/items/{owner}</c>).</summary>
/// <param name="Owner">Whose items.</param>
public sealed record ListItemsQuery(string Owner) : IQuery;

/// <summary>The items of an owner, oldest first.</summary>
/// <param name="Items">The items.</param>
public sealed record ItemList(IReadOnlyList<Item> Items);

/// <summary>
/// Who may own an item. The module requires it and does not implement it: the application knows its people, so the
/// host implements it, exactly once, and does not start without it.
/// </summary>
[RequiredPort]
public interface IOwnerDirectory {
    /// <summary>Whether <paramref name="owner"/> is someone the application knows.</summary>
    /// <param name="owner">The owner's name.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    ValueTask<bool> ExistsAsync(string owner, CancellationToken cancellationToken);
}

/// <summary>
/// A rule an item must satisfy before the module adds it. Other modules contribute rules; with none, the module adds
/// whatever is valid on its own.
/// </summary>
[ExtensionPoint]
public interface IItemRule {
    /// <summary>Why <paramref name="command"/> may not add its item, or <see langword="null"/> when it may.</summary>
    /// <param name="command">The item to add.</param>
    string? Refuse(AddItemCommand command);
}
