namespace Elarion.Abstractions.Modules;

/// <summary>
/// Names the one module that writes a shared-kernel entity (ADR-0107). Every module may read and join its table; only
/// the named module's code creates, changes or deletes its rows, so the entity's invariants live in one place.
/// </summary>
/// <remarks>
/// <para>
/// It belongs on an entity declared under no module, or published by the module that writes it. An entity inside a
/// module is that module's already, and another module's dependency on it is <c>ELMOD002</c>.
/// </para>
/// <para>
/// The build checks it, and nothing at run time reads it: <c>ELMOD032</c> reports a write in another module's code,
/// <c>ELMOD033</c> one in code under no module, such as a shared static helper or the host, and <c>ELMOD034</c> an
/// attribute that names no writer. The entity's own methods count as code of its writer. The check sees what the code
/// writes itself: <c>new</c>, an assignment, the change tracker and the bulk operations. It does not see a call to a
/// method of the entity that changes it, SQL text, or a write through reflection.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // Under no module: every module reads it, the Companies module writes it.
/// [WrittenBy("Companies")]
/// public sealed class CompanyBankAccount {
///     public Guid Id { get; set; }
///     public required string Iban { get; set; }
/// }
/// </code>
/// </example>
/// <param name="module">The module's name, as its <see cref="AppModuleAttribute"/> declares it.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = true)]
public sealed class WrittenByAttribute(string module) : Attribute {
    /// <summary>The name of the module that writes the entity.</summary>
    public string Module { get; } = module;
}
