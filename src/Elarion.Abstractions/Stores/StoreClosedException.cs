namespace Elarion.Abstractions.Stores;

/// <summary>
/// The store a thing is in is not served now: it is closed for a while, or it is being brought up to date. Whoever asked can come back
/// later; what it asked with is not wrong.
/// </summary>
/// <param name="message">What was asked for.</param>
public sealed class StoreClosedException(string message) : InvalidOperationException(message);
