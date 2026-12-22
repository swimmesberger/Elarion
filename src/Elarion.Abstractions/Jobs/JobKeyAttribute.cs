namespace Elarion.Abstractions.Jobs;

/// <summary>
/// Names what a job works on (ADR-0221): no two running jobs share a key, on any node and across every job that names the
/// same scope. A job whose key is taken waits until the running one ended; jobs with other keys run at once.
/// </summary>
/// <remarks>
/// <para>
/// Use it when two runs on one thing at the same time would be wrong: two deployments of one stack, a backup during a
/// deployment of the same stack. <c>[JobKey("stack", nameof(Command.StackId))]</c> on both jobs makes a backup of stack
/// 42 wait for the deployment of stack 42 and lets the deployment of stack 43 start. Without a member the scope is one
/// constant key, and every job that names it runs alone: <c>[JobKey("mailbox")]</c>. A key promises no order between
/// the jobs that wait for it.
/// </para>
/// <para>
/// The two rules a key takes part in differ in their tenants. A running job excludes every other job of its key across
/// the tenants of one database, as <c>[Exclusive]</c> does: the key names a thing, and two tenants that name the same
/// thing wait for each other. <see cref="JobAttribute.WhenWaiting"/> compares the key per tenant: under
/// <see cref="WhenWaiting.Keep"/>, <see cref="WhenWaiting.Replace"/> and <see cref="WhenWaiting.Merge"/> at most one job
/// of a name waits per tenant and key, and a job of one tenant is never kept for, replaced by or merged into one of
/// another. Under a store per tenant each tenant has a database of its own, and both rules hold inside it.
/// </para>
/// <para>
/// Scope and member follow <c>[Exclusive]</c>: the scope is not empty, holds no <c>:</c> and does not start with the
/// reserved <c>elarion.</c>; the member is a non-nullable <see cref="string"/>, <see cref="Guid"/>, integral type or enum
/// of the command. A key made of several values is a computed property of the command. A handler has at most one
/// <c>[JobKey]</c>, and only a <see cref="JobAttribute"/> handler has one; anything else is <c>ELJOB006</c>. Unlike
/// <c>[Exclusive]</c>, which holds a lock for a transaction, a key holds for the whole run, so it also serializes
/// <c>[NoTransaction]</c> jobs, and it holds only between jobs, not for direct calls of the handler.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Job("stacks.backup")]
/// [JobKey("stack", nameof(Command.StackId))]
/// public sealed class BackupStack(…) : IHandler&lt;BackupStack.Command, Result&lt;Unit&gt;&gt; { … }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class JobKeyAttribute : Attribute {
    /// <summary>Keys the job by <paramref name="scope"/> and, when given, the value of <paramref name="member"/>.</summary>
    /// <param name="scope">What is worked on (<c>"stack"</c>); not empty, without <c>:</c>, not starting with <c>elarion.</c>.</param>
    /// <param name="member">
    /// The name of the command's member whose value is the key (<c>nameof(Command.StackId)</c>); <see langword="null"/>
    /// for one constant key.
    /// </param>
    public JobKeyAttribute(string scope, string? member = null) {
        Scope = scope;
        Member = member;
    }

    /// <summary>What is worked on.</summary>
    public string Scope { get; }

    /// <summary>The name of the command's member whose value is the key; <see langword="null"/> for one constant key.</summary>
    public string? Member { get; }
}
