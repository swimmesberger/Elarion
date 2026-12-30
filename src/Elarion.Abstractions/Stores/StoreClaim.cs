namespace Elarion.Abstractions.Stores;

/// <summary>
/// The claim a principal names its store with, for a package that makes principals: a device signs in and is in a store. Registered as a
/// singleton by the package that brings the stores; without one, no principal needs such a claim.
/// </summary>
/// <param name="Type">The claim type, whose value is the store's key.</param>
public sealed record StoreClaim(string Type);
