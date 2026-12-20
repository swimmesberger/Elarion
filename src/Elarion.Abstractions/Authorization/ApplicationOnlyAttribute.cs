namespace Elarion.Abstractions.Authorization;

/// <summary>
/// Marks a handler that only the application runs, never a caller from outside it: a step that a job, a workflow or
/// another handler sends in process. The handler has no implicit permission, so it is in no permission catalog, grants
/// file or generated client, and it is refused with <c>Forbidden</c> when it is invoked outside an application call
/// (gRPC, a custom transport through <c>OperationInvoker</c>, a typed connection invoke, an endpoint of the application
/// that sends it through <c>IHandlerSender</c>).
/// </summary>
/// <remarks>
/// <para>
/// A handler with <c>[Job]</c> is application-only without the attribute: the job worker runs it. A handler of an
/// operation that callers call takes the operation's own permission instead (ADR-0141).
/// </para>
/// <para>
/// The build refuses an application-only handler that is offered to callers (<c>[Operation]</c> with a transport, or
/// <c>[HttpEndpoint]</c>: <c>ELAUTH017</c>), one that declares who may call it (<c>[RequirePermission]</c> and the other
/// requirements, or <c>[AllowAnonymous]</c>), an event consumer, a stream handler, and one whose response cannot carry
/// the refusal (<c>ELAUTH018</c>).
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [ApplicationOnly]   // sent by the export job, page by page; no caller calls it
/// public sealed class WriteExportPage(ISqlSession db) : IHandler&lt;WriteExportPage.Command, Result&lt;WriteExportPage.Response&gt;&gt; { … }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
public sealed class ApplicationOnlyAttribute : Attribute;
