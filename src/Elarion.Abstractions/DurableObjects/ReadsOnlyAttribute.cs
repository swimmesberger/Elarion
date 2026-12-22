namespace Elarion.Abstractions.DurableObjects;

/// <summary>
/// Marks a method of a durable object that only reads (spec 0074, FR-013): it waits for no other call and opens no
/// transaction, and sees the state last committed, or the one the caller's own transaction saved.
/// </summary>
/// <remarks>
/// A <c>[ReadsOnly]</c> method that sets the state or the alarm, or clears either, throws: nothing it changes would be
/// kept. Use it for a page that shows an object while calls change it.
/// </remarks>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class ReadsOnlyAttribute : Attribute;
