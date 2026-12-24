using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

// [Job] and [JobKey] (ADR-0221, spec 0068): a command handler that declares [Job] gets a JobDescriptor in its module's
// registration, with generated code that keys, merges, stores and runs its command, and, when it runs in a transaction,
// the completion stage directly inside the transaction stage. The declarations the store could not honour are build
// errors (ELJOB001 to ELJOB003, ELJOB005 to ELJOB007, ELJOB015); ELJOB004 is the enqueue analyzer's. [Schedule] is read beside
// [Job] (HandlerRegistrationGenerator.Schedules.cs, ELJOB008 to ELJOB010), and [AcrossTenants] (spec 0070, ELTEN002):
// the job of the whole application, which the descriptor marks with the neutral flag OwnStore.
public sealed partial class HandlerRegistrationGenerator {
    internal const string JobAttributeMetadataName = "Elarion.Abstractions.Jobs.JobAttribute";
    internal const string JobKeyAttributeMetadataName = "Elarion.Abstractions.Jobs.JobKeyAttribute";
    internal const string AcrossTenantsAttributeMetadataName = "Elarion.Abstractions.MultiTenancy.AcrossTenantsAttribute";
    private const string MergeableJobMetadataName = "Elarion.Abstractions.Jobs.IMergeableJob`1";

    // WhenWaiting.Merge's value in Elarion.Abstractions.
    private const int WhenWaitingMerge = 3;
    private const int MaxJobNameLength = 128;

    // A job as the generator emits it: its declared names and rules, the expression that builds the key's text from
    // `request` (null without [JobKey]), the scope and the value type a key of a value is made of (null without a key
    // member, spec 0073), whether the jobs of a key run in order and go on after a failure (spec 0104), whether its command merges, whether it runs in a transaction of its own, and whether it is a job
    // of the whole application ([AcrossTenants], spec 0070).
    internal sealed record JobInfo(
        string Name,
        EquatableArray<string> Aliases,
        string Queue,
        EquatableArray<string> OtherQueues,
        string? Retry,
        long? MaxPostponedTicks,
        int WhenWaitingValue,
        int OnInterruptedValue,
        string? KeyExpression,
        string? KeyScope,
        string? KeyValueType,
        bool InOrder,
        bool ContinueAfterFailure,
        bool Merges,
        bool RunsInTransaction,
        bool OwnStore,
        JobScheduleInfo? Schedule,
        LocationInfo Location);

    private static readonly DiagnosticDescriptor JobNameDescriptor = new(
        "ELJOB001",
        "Job name cannot be used",
        "Handler '{0}' declares the job {1} '{2}', which cannot be used: {3}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor DuplicateJobNameDescriptor = new(
        "ELJOB002",
        "Two jobs share a name",
        "The job name '{0}' is declared by more than one job of this compilation ({1}); a stored job of it would run with "
        + "either. Rename one, and list a former name in the Aliases of one job only.",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor JobNotOnCommandHandlerDescriptor = new(
        "ELJOB003",
        "[Job] is not on the handler of a command",
        "'{0}' declares [Job], but {1}; put [Job] on the handler of a command class",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor JobWithCallerDescriptor = new(
        "ELJOB005",
        "A job has no caller",
        "Handler '{0}' declares [Job] and {1}, but a job's run is the application's code, in a scope without a user: {2}. "
        + "Remove {1}, or give the job a handler of its own.",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor JobKeyDescriptor = new(
        "ELJOB006",
        "[JobKey] cannot be used",
        "'{0}' declares [JobKey(\"{1}\")]: {2}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor JobMergeWithoutMergeableDescriptor = new(
        "ELJOB007",
        "WhenWaiting.Merge on a command that cannot merge",
        "Handler '{0}' declares [Job(WhenWaiting = WhenWaiting.Merge)], but its command '{1}' does not implement "
        + "IMergeableJob<{1}>; implement its static Merge, or choose another WhenWaiting",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor JobMaxPostponedDescriptor = new(
        "ELJOB015",
        "MaxPostponed cannot be used",
        "Handler '{0}' declares [Job(MaxPostponed = \"{1}\")], which {2}; write a time above zero such as \"36h\" or "
        + "\"3d\" (a number with ms, s, m, h or d)",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor AcrossTenantsDescriptor = new(
        "ELTEN002",
        "[AcrossTenants] cannot be used",
        "'{0}' declares [AcrossTenants], but {1}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    /// Reads <c>[Job]</c> and <c>[JobKey]</c> of a handler. Returns <see langword="null"/> when the handler is no job, or
    /// when a declaration is unusable (<c>ELJOB001</c>, <c>ELJOB003</c>, <c>ELJOB005</c> to <c>ELJOB007</c>,
    /// <c>ELJOB015</c>), so no descriptor of a job the store could not honour is registered.
    /// </summary>
    private static JobInfo? ParseJob(
        ClassDeclarationSyntax classDecl,
        INamedTypeSymbol classSymbol,
        ITypeSymbol requestType,
        Compilation compilation,
        string handlerFqn,
        bool hasTransaction,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        var job = FindAttribute(classSymbol, JobAttributeMetadataName);
        var key = FindAttribute(classSymbol, JobKeyAttributeMetadataName);
        var schedule = FindAttribute(classSymbol, ScheduleAttributeMetadataName);
        var acrossTenants = FindAttribute(classSymbol, AcrossTenantsAttributeMetadataName);
        if (job is null) {
            if (acrossTenants is not null)
                diagnostics.Add(DiagnosticInfo.Create(
                    AcrossTenantsDescriptor, AttributeLocation(acrossTenants, classDecl), handlerFqn,
                    "the handler declares no [Job]; only a job runs across tenants. Add [Job(\"name\")] and "
                    + "[NoTransaction], or remove [AcrossTenants]"));
            if (key is not null)
                diagnostics.Add(DiagnosticInfo.Create(
                    JobKeyDescriptor, AttributeLocation(key, classDecl), handlerFqn, KeyScope(key),
                    "only a job has a key; add [Job(\"name\")] to the handler, or remove [JobKey]"));
            if (schedule is not null)
                diagnostics.Add(DiagnosticInfo.Create(
                    ScheduleWithoutJobDescriptor, AttributeLocation(schedule, classDecl), handlerFqn,
                    "the handler declares no [Job]"));
            return null;
        }

        var location = AttributeLocation(job, classDecl);
        var requestDisplay = requestType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        if (!ImplementsCommand(requestType, compilation)) {
            diagnostics.Add(DiagnosticInfo.Create(
                JobNotOnCommandHandlerDescriptor, location, handlerFqn,
                $"its request '{requestDisplay}' is not a command (a query or an event is no job)"));
            return null;
        }

        // The completion stage recognises the dispatched run by the command's instance, which a struct does not keep.
        if (requestType.IsValueType) {
            diagnostics.Add(DiagnosticInfo.Create(
                JobNotOnCommandHandlerDescriptor, location, handlerFqn,
                $"its command '{requestDisplay}' is a struct; a job's command is a class, whose instance the run is "
                + "recognised by"));
            return null;
        }

        var valid = true;
        var name = job.ConstructorArguments.Length > 0 ? job.ConstructorArguments[0].Value as string : null;
        valid &= CheckJobName(name, "name", handlerFqn, location, diagnostics);

        var aliases = new List<string>();
        var queue = "default";
        var otherQueues = new List<string>();
        string? retry = null;
        long? maxPostponed = null;
        var whenWaiting = 0;
        var onInterrupted = 0;
        foreach (var named in job.NamedArguments)
            switch (named.Key) {
                case "Aliases" when named.Value.Kind == TypedConstantKind.Array:
                    foreach (var alias in named.Value.Values) {
                        var value = alias.Value as string;
                        if (CheckJobName(value, "former name", handlerFqn, location, diagnostics)) {
                            if (value != name && !aliases.Contains(value!))
                                aliases.Add(value!);
                        }
                        else {
                            valid = false;
                        }
                    }

                    break;
                case "Queue":
                    queue = named.Value.Value as string ?? "";
                    valid &= CheckJobName(queue, "queue", handlerFqn, location, diagnostics);
                    break;
                // Spec 0084, FR-001: the further queues an enqueue may name, with the rules of a queue.
                case "OtherQueues" when named.Value.Kind == TypedConstantKind.Array:
                    foreach (var other in named.Value.Values) {
                        var value = other.Value as string;
                        if (CheckJobName(value, "queue", handlerFqn, location, diagnostics)) {
                            if (!otherQueues.Contains(value!))
                                otherQueues.Add(value!);
                        }
                        else {
                            valid = false;
                        }
                    }

                    break;
                case "Retry" when named.Value.Value is string policy && policy.Trim().Length > 0:
                    retry = policy;
                    break;
                // Spec 0092, FR-007, FR-008: a duration the build reads, so every node of a build knows the same limit.
                case "MaxPostponed" when named.Value.Value is string text:
                    var limit = ParseDuration(text);
                    if (limit > TimeSpan.Zero) {
                        maxPostponed = limit.Value.Ticks;
                    }
                    else {
                        diagnostics.Add(DiagnosticInfo.Create(
                            JobMaxPostponedDescriptor, location, handlerFqn, text,
                            limit is null ? "is no duration" : "is not more than zero"));
                        valid = false;
                    }

                    break;
                case "WhenWaiting" when named.Value.Value is int value:
                    whenWaiting = value;
                    break;
                case "OnInterrupted" when named.Value.Value is int value:
                    onInterrupted = value;
                    break;
            }

        // ELJOB005: a job's run has no caller and no user. [Idempotent] reads a key only a caller sends, and a resource
        // rule ([RequireResource]) is checked on every call against the user of the scope, so it would refuse every
        // run. What an operation says about who may call concerns its callers only, and the worker's run evaluates none
        // of it, so [Job] stands beside [Operation] (ADR-0245, point 9).
        if (FindAttribute(classSymbol, IdempotentAttributeMetadataName) is not null) {
            diagnostics.Add(DiagnosticInfo.Create(
                JobWithCallerDescriptor, location, handlerFqn, "[Idempotent]",
                "its key is one a caller sends, and a job's run is recognised by its id (IJobContext.JobId)"));
            valid = false;
        }

        if (HasInheritedAttribute(classSymbol, RequireResourceAttributeMetadataName)) {
            diagnostics.Add(DiagnosticInfo.Create(
                JobWithCallerDescriptor, location, handlerFqn, "[RequireResource]",
                "a resource rule is checked on every call against the user of the scope, so it would refuse every run; "
                + "check the record in the operation that enqueues the job, or in the handler"));
            valid = false;
        }

        string? keyExpression = null;
        string? keyScope = null;
        string? keyValueType = null;
        var inOrder = false;
        var continueAfterFailure = false;
        if (key is not null) {
            keyExpression = ParseJobKey(key, classDecl, requestType, handlerFqn, diagnostics, out keyScope,
                out keyValueType);
            valid &= keyExpression is not null;
            valid &= ParseOrder(key, whenWaiting, classDecl, handlerFqn, diagnostics, out inOrder, out continueAfterFailure);
        }

        var merges = whenWaiting == WhenWaitingMerge;
        if (merges && !ImplementsMergeable(requestType, compilation)) {
            diagnostics.Add(DiagnosticInfo.Create(
                JobMergeWithoutMergeableDescriptor, location, handlerFqn, requestDisplay));
            valid = false;
        }

        // ELTEN002 (spec 0070, FR-004): a job of the whole application is kept apart from every tenant's data, so no unit
        // of work holds both; under a store per tenant they are even different databases.
        if (acrossTenants is not null && hasTransaction) {
            diagnostics.Add(DiagnosticInfo.Create(
                AcrossTenantsDescriptor, AttributeLocation(acrossTenants, classDecl), handlerFqn,
                "the handler runs in a transaction, and a job across tenants has no transaction to run in: it runs in no "
                + "tenant, beside the data of every tenant, and its SQL session is the application's own store. Add "
                + "[NoTransaction], and do a tenant's work through ITenantLoop, which hands out a scope on that tenant's "
                + "store"));
            valid = false;
        }

        // [Schedule] (spec 0069): the job enqueued by the clock.
        var scheduled = schedule is null
            ? null
            : ParseSchedule(schedule, classDecl, requestType, handlerFqn, diagnostics, ref valid);

        if (!valid)
            return null;

        // The default queue is declared already; named again among the others it is no further queue.
        otherQueues.Remove(queue);
        return new JobInfo(
            name!, aliases.ToImmutableArray(), queue, otherQueues.ToImmutableArray(), retry, maxPostponed, whenWaiting, onInterrupted, keyExpression, keyScope,
            keyValueType, inOrder, continueAfterFailure, merges,
            hasTransaction, acrossTenants is not null, scheduled, LocationInfo.From(location));
    }

    // A name, a former name or a queue: dot-separated segments of letters, digits, '_' and '-', each starting with a
    // letter, so it reads the same in the store, in a log line and in the configuration (Jobs:Queues:<name>).
    private static bool CheckJobName(
        string? value, string what, string handlerFqn, Location location, ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        if (JobNameProblem(value) is not { } problem)
            return true;

        diagnostics.Add(DiagnosticInfo.Create(JobNameDescriptor, location, handlerFqn, what, value ?? "", problem));
        return false;
    }

    /// <summary>Why <paramref name="name"/> cannot name a job, or <see langword="null"/> when it can.</summary>
    internal static string? JobNameProblem(string? name) {
        if (name is null || name.Trim().Length == 0)
            return "it is empty; name the work (\"invoices.sendEmail\")";

        if (name.Length > MaxJobNameLength)
            return $"it is longer than {MaxJobNameLength} characters";

        foreach (var segment in name.Split('.')) {
            if (segment.Length == 0 || !IsAsciiLetter(segment[0]))
                return "each dot-separated segment starts with a letter (\"invoices.sendEmail\")";

            foreach (var c in segment)
                if (!IsAsciiLetter(c) && c is not (>= '0' and <= '9') && c != '_' && c != '-')
                    return $"'{c}' is not allowed; use letters, digits, '_' and '-' in dot-separated segments";
        }

        return null;
    }

    private static bool IsAsciiLetter(char c) {
        return c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    }

    // [JobKey] reuses the scope and member rules of [Exclusive] (ADR-0156), with at most one member: the expression that
    // builds the key's text from `request`, or null when the declaration is unusable (ELJOB006). A member also gives the
    // scope and the type of the value a waiting job is found by (spec 0073).
    private static string? ParseJobKey(
        AttributeData key,
        ClassDeclarationSyntax classDecl,
        ITypeSymbol requestType,
        string handlerFqn,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics,
        out string? keyScope,
        out string? keyValueType) {
        keyScope = null;
        keyValueType = null;
        var location = AttributeLocation(key, classDecl);
        var scope = KeyScope(key);
        if (ScopeProblem(scope) is { } problem) {
            diagnostics.Add(DiagnosticInfo.Create(JobKeyDescriptor, location, handlerFqn, scope, problem));
            return null;
        }

        var memberName = key.ConstructorArguments.Length > 1 ? key.ConstructorArguments[1].Value as string : null;
        if (memberName is null)
            return FormatStringLiteral(scope);

        if (FindKeyMember(requestType, memberName) is not { } member) {
            diagnostics.Add(DiagnosticInfo.Create(
                JobKeyDescriptor, location, handlerFqn, scope,
                $"the command '{requestType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}' has no "
                + $"readable instance property or field '{memberName}'; name it with nameof(Command.Member)"));
            return null;
        }

        var memberType = member switch {
            IPropertySymbol property => property.Type,
            IFieldSymbol field => field.Type,
            _ => null
        };
        if (memberType is null || KeyExpression(memberType, member.Name) is not { } text) {
            diagnostics.Add(DiagnosticInfo.Create(
                JobKeyDescriptor, location, handlerFqn, scope,
                $"the member '{memberName}' is of type "
                + $"'{memberType?.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat) ?? "?"}'; a key is a "
                + "non-nullable string, Guid, integral type or enum (a key of several values is a computed property)"));
            return null;
        }

        keyScope = scope;
        keyValueType = WaitingKeyType(memberType);
        return "string.Concat(" + FormatStringLiteral(scope + ":") + ", " + text + ")";
    }

    // Spec 0104, FR-020, FR-027: the order of a key. A job that is kept, replaced or merged has no one place in it.
    private static bool ParseOrder(
        AttributeData key,
        int whenWaiting,
        ClassDeclarationSyntax classDecl,
        string handlerFqn,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics,
        out bool inOrder,
        out bool continueAfterFailure) {
        inOrder = false;
        continueAfterFailure = false;
        foreach (var named in key.NamedArguments)
            switch (named.Key) {
                case "InOrder":
                    inOrder = named.Value.Value is true;
                    break;
                case "ContinueAfterFailure":
                    continueAfterFailure = named.Value.Value is true;
                    break;
            }

        var problem = inOrder && whenWaiting != 0
            ? "InOrder runs every job of the key in the order of its enqueues, and WhenWaiting.Keep, Replace and Merge keep "
              + "one waiting job in place of several; remove WhenWaiting from [Job], or InOrder"
            : continueAfterFailure && !inOrder
                ? "ContinueAfterFailure says what the jobs behind a failed one do, and without InOrder no job is behind "
                  + "another; add InOrder = true, or remove it"
                : null;
        if (problem is null)
            return true;

        diagnostics.Add(DiagnosticInfo.Create(
            JobKeyDescriptor, AttributeLocation(key, classDecl), handlerFqn, KeyScope(key), problem));
        return false;
    }

    /// <summary>
    /// The type of the value <c>IJobs.FindWaitingAsync</c> and <c>IJobs.CancelWaitingAsync</c> take for a
    /// <c>[JobKey]</c> member of <paramref name="memberType"/> (spec 0073): <c>string</c>, <c>global::System.Guid</c>, or
    /// <c>long</c> for an integral type or an enum, whose key is its underlying value; <see langword="null"/> for a type
    /// that cannot be a key.
    /// </summary>
    internal static string? WaitingKeyType(ITypeSymbol memberType) {
        if (memberType.SpecialType == SpecialType.System_String)
            return "string";

        if (memberType.ToDisplayString() == "System.Guid")
            return "global::System.Guid";

        var integral = memberType is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying }
            ? underlying.SpecialType
            : memberType.SpecialType;
        return IntegralCast(integral) is null ? null : "long";
    }

    private static string KeyScope(AttributeData key) {
        return key.ConstructorArguments.Length > 0 ? key.ConstructorArguments[0].Value as string ?? "" : "";
    }

    private static bool ImplementsMergeable(ITypeSymbol requestType, Compilation compilation) {
        if (compilation.GetTypeByMetadataName(MergeableJobMetadataName) is not { } mergeable)
            return false;

        var self = mergeable.Construct(requestType);
        foreach (var contract in requestType.AllInterfaces)
            if (SymbolEqualityComparer.Default.Equals(contract, self))
                return true;

        return false;
    }

    // Whether the handler or a base type carries the attribute; the authorization attributes are inherited, as the
    // authorization stage reads them.
    private static bool HasInheritedAttribute(INamedTypeSymbol classSymbol, string metadataName) {
        foreach (var attribute in EnumerateInheritedAttributes(classSymbol))
            if (attribute.AttributeClass?.ToDisplayString() == metadataName)
                return true;

        return false;
    }

    private static AttributeData? FindAttribute(INamedTypeSymbol classSymbol, string metadataName) {
        foreach (var attribute in classSymbol.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == metadataName)
                return attribute;

        return null;
    }

    private static Location AttributeLocation(AttributeData attribute, ClassDeclarationSyntax classDecl) {
        return attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? classDecl.Identifier.GetLocation();
    }

    /// <summary>
    /// <c>[Job]</c> or <c>[JobKey]</c> on a class that is no handler the generator registers (<c>ELJOB003</c>,
    /// <c>ELJOB006</c>): not a concrete, non-generic class that implements <c>IHandler&lt;TRequest, TResponse&gt;</c>. On
    /// a handler, the handler discovery reads them.
    /// </summary>
    private static EquatableArray<DiagnosticInfo> CheckJobSite(GeneratorAttributeSyntaxContext ctx, bool isKey) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type || ctx.Attributes.Length == 0)
            return EquatableArray<DiagnosticInfo>.Empty;

        if (!type.IsAbstract && !type.IsGenericType && HandlerShape.FindHandlerInterface(type) is not null
            && type.ContainingNamespace?.ToDisplayString() != "Elarion.Pipeline")
            return EquatableArray<DiagnosticInfo>.Empty;

        // A [JobKey] beside a misplaced [Job] is said by the [Job]'s diagnostic.
        if (isKey && FindAttribute(type, JobAttributeMetadataName) is not null)
            return EquatableArray<DiagnosticInfo>.Empty;

        var attribute = ctx.Attributes[0];
        var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()
                       ?? type.Locations.FirstOrDefault();
        var display = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var reason = type.IsAbstract || type.IsGenericType
            ? "it is abstract or generic, and only a concrete handler class runs"
            : "it does not implement IHandler<TRequest, TResponse>";
        var diagnostic = isKey
            ? DiagnosticInfo.Create(JobKeyDescriptor, location, display, KeyScope(attribute),
                reason + "; only a job's handler has a key")
            : DiagnosticInfo.Create(JobNotOnCommandHandlerDescriptor, location, display, reason);
        return ImmutableArray.Create(diagnostic);
    }

    /// <summary>
    /// <c>[AcrossTenants]</c> on a class that is no handler the generator registers (<c>ELTEN002</c>); on a handler, the
    /// handler discovery reads it.
    /// </summary>
    private static EquatableArray<DiagnosticInfo> CheckAcrossTenantsSite(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type || ctx.Attributes.Length == 0)
            return EquatableArray<DiagnosticInfo>.Empty;

        if (!type.IsAbstract && !type.IsGenericType && HandlerShape.FindHandlerInterface(type) is not null
            && type.ContainingNamespace?.ToDisplayString() != "Elarion.Pipeline")
            return EquatableArray<DiagnosticInfo>.Empty;

        // Beside a misplaced [Job], the [Job]'s diagnostic says it.
        if (FindAttribute(type, JobAttributeMetadataName) is not null)
            return EquatableArray<DiagnosticInfo>.Empty;

        var attribute = ctx.Attributes[0];
        var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()
                       ?? type.Locations.FirstOrDefault();
        var reason = type.IsAbstract || type.IsGenericType
            ? "it is abstract or generic, and only a concrete job handler runs across tenants"
            : "it does not implement IHandler<TRequest, TResponse>; only a job's handler runs across tenants";
        return ImmutableArray.Create(DiagnosticInfo.Create(
            AcrossTenantsDescriptor, location, type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), reason));
    }

    // ELJOB002: a name or former name declared by more than one job of the compilation, reported at each job but the
    // first in handler order.
    private static void ReportDuplicateJobNames(SourceProductionContext spc, EquatableArray<HandlerInfo> handlers) {
        var owners = new Dictionary<string, List<HandlerInfo>>(StringComparer.Ordinal);
        foreach (var handler in handlers.OrderBy(static h => h.HandlerFqn, StringComparer.Ordinal)) {
            if (handler.Job is not { } job)
                continue;

            foreach (var name in job.Aliases.AsImmutableArray.Insert(0, job.Name)) {
                if (!owners.TryGetValue(name, out var list))
                    owners[name] = list = [];

                if (!list.Contains(handler))
                    list.Add(handler);
            }
        }

        foreach (var entry in owners.OrderBy(static e => e.Key, StringComparer.Ordinal)) {
            if (entry.Value.Count < 2)
                continue;

            var names = string.Join(", ", entry.Value.Select(static h => h.HandlerName));
            foreach (var handler in entry.Value.Skip(1))
                spc.ReportDiagnostic(DiagnosticInfo
                    .Create(DuplicateJobNameDescriptor, handler.Job!.Location, entry.Key, names)
                    .ToDiagnostic());
        }
    }

    // The completion stage (ADR-0221): directly inside the transaction stage, so a repeated run of the transaction
    // (ADR-0147) repeats it; attached when the host registers the job context, which the composition entry does.
    private static void AppendJobCompletionDecorator(StringBuilder sb, HandlerInfo handler, string indent) {
        // An integration-event consumer is a job too where the job store delivers events (spec 0104).
        if (handler.Job is not { RunsInTransaction: true } && handler.EventConsumerKey is null
            && handler.Idempotent?.Owner is null)
            return;

        sb.AppendLine(
            $"{indent}if (sp.GetService<global::Elarion.Abstractions.Jobs.IJobContext>() is {{ }} __jobContext)");
        sb.AppendLine($"{indent}{{");
        sb.AppendLine(
            $"{indent}    handler = new global::Elarion.Pipeline.JobCompletionDecorator<{handler.RequestFqn}, {handler.ResponseFqn}>(handler, __jobContext);");
        AppendPipelineStep(sb, indent + "    ", "global::Elarion.Pipeline.JobCompletionDecorator<,>", true);
        sb.AppendLine($"{indent}}}");
    }

    // The descriptor and the code it points at: the key, the merge, the JSON round trip through the canonical options'
    // generated metadata (so it works under NativeAOT), and the dispatch through the handler's registered pipeline, which
    // the worker resolves as the application does: the handler, never the way in (ADR-0246).
    private static void AppendJobMembers(StringBuilder sb, HandlerInfo handler) {
        if (handler.Job is not { } job)
            return;

        var command = handler.RequestFqn;
        const string jobs = "global::Elarion.Abstractions.Jobs";
        const string json = "global::System.Text.Json";
        var typeInfo = $"({json}.Serialization.Metadata.JsonTypeInfo<{command}>)options.GetTypeInfo(typeof({command}))";
        // A handler that answers a value (Result<T>): a job of it that runs as a workflow step keeps the value for the run
        // (spec 0083, FR-012).
        var answers = handler.ResponseFqn.StartsWith("global::Elarion.Abstractions.Result<", System.StringComparison.Ordinal)
                      && handler.ResponseFqn != "global::Elarion.Abstractions.Result<global::Elarion.Abstractions.Results.Unit>";

        sb.AppendLine();
        sb.AppendLine($"    internal static {jobs}.JobDescriptor __JobDescriptor(string module) => new()");
        sb.AppendLine("    {");
        sb.AppendLine($"        Name = {FormatStringLiteral(job.Name)},");
        sb.AppendLine($"        Aliases = {FormatStringArray(job.Aliases.AsImmutableArray)},");
        sb.AppendLine("        Module = module,");
        sb.AppendLine($"        HandlerType = typeof({handler.HandlerFqn}),");
        sb.AppendLine($"        CommandType = typeof({command}),");
        sb.AppendLine($"        Queue = {FormatStringLiteral(job.Queue)},");
        if (job.OtherQueues.Count > 0)
            sb.AppendLine($"        OtherQueues = {FormatStringArray(job.OtherQueues.AsImmutableArray)},");
        if (job.Retry is not null)
            sb.AppendLine($"        RetryPolicy = {FormatStringLiteral(job.Retry)},");
        if (job.MaxPostponedTicks is { } maxPostponed)
            sb.AppendLine(
                $"        MaxPostponed = global::System.TimeSpan.FromTicks({maxPostponed.ToString(CultureInfo.InvariantCulture)}L),");
        sb.AppendLine($"        WhenWaiting = ({jobs}.WhenWaiting){job.WhenWaitingValue},");
        sb.AppendLine($"        OnInterrupted = ({jobs}.OnInterrupted){job.OnInterruptedValue},");
        sb.AppendLine($"        RunsInTransaction = {(job.RunsInTransaction ? "true" : "false")},");
        if (job.OwnStore)
            sb.AppendLine("        OwnStore = true,");
        if (job.KeyExpression is not null)
            sb.AppendLine("        Key = __JobKey,");
        // A schedule's job without [JobKey] has its name as its key, so two of its runs never run at once (FR-013).
        else if (job.Schedule is not null)
            sb.AppendLine($"        Key = static _ => {FormatStringLiteral(job.Name)},");
        if (job.InOrder)
            sb.AppendLine("        InOrder = true,");
        if (job.ContinueAfterFailure)
            sb.AppendLine("        ContinueAfterFailure = true,");
        if (job.KeyScope is not null && job.KeyValueType is not null) {
            sb.AppendLine($"        KeyScope = {FormatStringLiteral(job.KeyScope)},");
            sb.AppendLine($"        KeyValueType = typeof({job.KeyValueType}),");
        }
        if (job.Merges)
            sb.AppendLine("        Merge = __JobMerge,");
        AppendJobSchedule(sb, handler, job);
        sb.AppendLine("        Serialize = __JobSerialize,");
        sb.AppendLine("        Deserialize = __JobDeserialize,");
        if (answers)
            sb.AppendLine("        SerializeAnswer = __JobAnswer,");
        sb.AppendLine("        DispatchAsync = __JobDispatchAsync,");
        sb.AppendLine("    };");

        if (job.KeyExpression is not null) {
            sb.AppendLine();
            sb.AppendLine("    private static string __JobKey(object command)");
            sb.AppendLine("    {");
            sb.AppendLine($"        var request = ({command})command;");
            sb.AppendLine($"        return {job.KeyExpression};");
            sb.AppendLine("    }");
        }

        if (job.Merges) {
            // Through a type parameter, so an explicitly implemented static Merge is found as well.
            sb.AppendLine();
            sb.AppendLine(
                $"    private static object __JobMerge(object waiting, object next) => __MergeJob(({command})waiting, ({command})next);");
            sb.AppendLine();
            sb.AppendLine(
                $"    private static T __MergeJob<T>(T waiting, T next) where T : {jobs}.IMergeableJob<T> => T.Merge(waiting, next);");
        }

        sb.AppendLine();
        sb.AppendLine($"    private static string __JobSerialize(object command, {json}.JsonSerializerOptions options) =>");
        sb.AppendLine($"        {json}.JsonSerializer.Serialize(({command})command, {typeInfo});");
        sb.AppendLine();
        sb.AppendLine($"    private static object __JobDeserialize(string stored, {json}.JsonSerializerOptions options) =>");
        sb.AppendLine($"        {json}.JsonSerializer.Deserialize(stored, {typeInfo})");
        sb.AppendLine(
            $"        ?? throw new {json}.JsonException({FormatStringLiteral($"The stored command of the job '{job.Name}' is null.")});");
        if (answers) {
            sb.AppendLine();
            sb.AppendLine($"    private static string? __JobAnswer(object response, {json}.JsonSerializerOptions options) =>");
            sb.AppendLine($"        global::Elarion.Jobs.JobAnswers.Serialize((({handler.ResponseFqn})response).Value, options);");
        }

        sb.AppendLine();
        sb.AppendLine(
            "    private static async global::System.Threading.Tasks.ValueTask<global::Elarion.Abstractions.AppError?> __JobDispatchAsync(");
        sb.AppendLine(
            "        global::System.IServiceProvider services, object command, global::System.Threading.CancellationToken ct)");
        sb.AppendLine("    {");
        // A job runs on behalf of the application, without a user: it resolves the handler, where who may call is not
        // asked (ADR-0246), and a resource rule, which would refuse a run without a user, is refused by the generator
        // (ELJOB005).
        sb.AppendLine(
            $"        var response = await services.GetRequiredService<global::Elarion.Abstractions.IHandler<{command}, {handler.ResponseFqn}>>()");
        sb.AppendLine($"            .HandleAsync(({command})command, ct).ConfigureAwait(false);");
        if (answers && !job.RunsInTransaction) {
            // Without a transaction there is no completion stage to keep the answer: the dispatch hands it over, and the
            // worker writes it with the job's end.
            sb.AppendLine(
                "        if (global::Elarion.Abstractions.ResultInspection.TryGetError(response, out var error)) return error;");
            sb.AppendLine("        global::Elarion.Jobs.JobAnswers.Answered(services, response);");
            sb.AppendLine("        return null;");
        }
        else {
            sb.AppendLine(
                "        return global::Elarion.Abstractions.ResultInspection.TryGetError(response, out var error) ? error : null;");
        }
        sb.AppendLine("    }");
    }
}
