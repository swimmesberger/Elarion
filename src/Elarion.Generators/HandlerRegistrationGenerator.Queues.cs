using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

// [Queue] (ADR-0275): the handler of a queue's message, alone or as a Batch<T>, gets a unit of work of its own as a command
// does, the completion stage directly inside it, and a QueueHandlerDescriptor in its module's registration.
public sealed partial class HandlerRegistrationGenerator {
    internal const string QueueAttributeMetadataName = "Elarion.Abstractions.Queues.QueueAttribute";
    private const string ConsumeQueueAttributeMetadataName = "Elarion.Abstractions.Queues.ConsumeQueueAttribute";
    private const string BatchDisplay = "Elarion.Abstractions.Queues.Batch<T>";
    private const string DeadMessageDisplay = "Elarion.Abstractions.Queues.DeadMessage<T>";
    private const string DeadSuffix = ".dead"; // DeadMessageBody.Suffix
    internal const int DefaultMaxAttempts = 10; // ConsumeQueueAttribute.DefaultMaxAttempts
    private const int DefaultBatchSize = 100;

    // The handler of a queue as the generator emits it: the name and former names, the message type, the queue whose dead
    // messages it takes when it takes those, whether the handler takes a batch, its tuning, and the message's key: the expression that makes its text from `request`, whether its
    // messages run in order and go on after a dead one, what a send does while one waits, and how long a message may wait to begin.
    internal sealed record QueueInfo(
        string Name,
        EquatableArray<string> Aliases,
        string MessageFqn,
        string? DeadOf,
        bool IsBatch,
        int BatchSize,
        int MaxAttempts,
        string? KeyExpression,
        bool InOrder,
        bool ContinueAfterFailure,
        int OneWaitingValue,
        long? ExpiresTicks,
        LocationInfo Location);

    private static readonly DiagnosticDescriptor QueueNameDescriptor = new(
        "ELQUE001",
        "Queue name cannot be used",
        "The message '{0}' declares the queue {1} '{2}', which cannot be used: {3}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor DuplicateQueueDescriptor = new(
        "ELQUE002",
        "Two handlers take the messages of one queue",
        "The messages of the queue '{0}' are handled by more than one handler of this compilation ({1}), and a message is "
        + "handled once. Keep one handler, or publish an event, which every consumer gets.",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor QueueKeyDescriptor = new(
        "ELQUE003",
        "The key, order or expiry of a queue cannot be used",
        "The message '{0}' declares [Queue(\"{1}\")]: {2}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ConsumeQueueDescriptor = new(
        "ELQUE004",
        "[ConsumeQueue] cannot be used",
        "'{0}' declares [ConsumeQueue], but {1}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor NoQueueDescriptor = new(
        "ELQUE005",
        "A handler takes messages of no queue",
        "'{0}' takes '{1}', but '{2}' is no message of a queue, so nothing would ever call it. Mark the message with "
        + "[Queue(\"name\")].",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    /// The message a request carries: the <c>T</c> of a <c>Batch&lt;T&gt;</c>, of a <c>DeadMessage&lt;T&gt;</c> or of a batch of
    /// those, or the request itself.
    /// </summary>
    internal static ITypeSymbol MessageOf(ITypeSymbol requestType) {
        return Unwrap(Unwrap(requestType, BatchDisplay), DeadMessageDisplay);
    }

    private static ITypeSymbol Unwrap(ITypeSymbol type, string wrapper) {
        return type is INamedTypeSymbol { IsGenericType: true } wrapped && wrapped.OriginalDefinition.ToDisplayString() == wrapper
            ? wrapped.TypeArguments[0]
            : type;
    }

    /// <summary>
    /// Reads <c>[Queue]</c> of the message a handler takes and <c>[ConsumeQueue]</c> of the handler. Returns
    /// <see langword="null"/> for a handler of no queue, or when a declaration is unusable (<c>ELQUE001</c>, <c>ELQUE003</c>,
    /// <c>ELQUE004</c>), so nothing the queue could not honour is registered.
    /// </summary>
    private static QueueInfo? ParseQueue(
        ClassDeclarationSyntax classDecl,
        INamedTypeSymbol classSymbol,
        ITypeSymbol requestType,
        string handlerFqn,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        var tuning = FindAttribute(classSymbol, ConsumeQueueAttributeMetadataName);
        var message = MessageOf(requestType);
        var queue = message is INamedTypeSymbol marked ? FindAttribute(marked, QueueAttributeMetadataName) : null;
        // A webhook that was received is the message of a queue too, one its receiver declares (ADR-0313).
        var received = queue is null && message is INamedTypeSymbol webhook ? FindAttribute(webhook, WebhookReceiverGenerator.AttributeMetadataName) : null;
        if (message is not INamedTypeSymbol messageType
            || (received is null && (queue is null || queue.ConstructorArguments.Length == 0 || queue.ConstructorArguments[0].Value is not string))) {
            if (tuning is not null)
                diagnostics.Add(DiagnosticInfo.Create(ConsumeQueueDescriptor, AttributeLocation(tuning, classDecl), handlerFqn,
                    $"its request '{Short(requestType)}' is no message of a queue; mark the message with [Queue(\"name\")], or "
                    + "remove [ConsumeQueue]"));
            else if (!SymbolEqualityComparer.Default.Equals(message, requestType)
                     && JournalRegistrationGenerator.JournalOf(Unwrap(requestType, BatchDisplay)) is null
                     && FindAttribute(classSymbol, ConsumeJournalAttributeMetadataName) is null)
                diagnostics.Add(DiagnosticInfo.Create(NoQueueDescriptor, classDecl.Identifier.GetLocation(), handlerFqn, Short(requestType),
                    Short(message)));
            return null;
        }

        // The message may lie in another compilation, where its attribute has no place to point at.
        var declaration = (queue ?? received)!;
        var location = declaration.ApplicationSyntaxReference?.SyntaxTree is { } tree && classDecl.SyntaxTree is { } own && tree == own
            ? AttributeLocation(declaration, classDecl)
            : classDecl.Identifier.GetLocation();
        var problems = new List<DiagnosticInfo>();
        var declared = queue is not null ? ReadQueue(messageType, queue, location, problems) : WebhookReceiverGenerator.QueueOf(messageType);
        var name = declared?.Name ?? "";
        foreach (var problem in problems) diagnostics.Add(problem);
        var usable = declared is not null;

        var batchSize = DefaultBatchSize;
        var maxAttempts = DefaultMaxAttempts;
        var element = Unwrap(requestType, BatchDisplay);
        var isBatch = !SymbolEqualityComparer.Default.Equals(element, requestType);
        var isDead = !SymbolEqualityComparer.Default.Equals(message, element);
        if (!isDead && FindAttribute(messageType, OutsideConsumerGenerator.AttributeMetadataName) is not null) {
            diagnostics.Add(DiagnosticInfo.Create(OutsideConsumerGenerator.InvalidOutside, classDecl.Identifier.GetLocation(), Short(messageType),
                $"'{handlerFqn}' handles it in the application, and a message has one consumer; remove the handler, or [ConsumedOutside]"));
            usable = false;
        }

        if (isDead && usable) usable &= CheckQueueName(name + DeadSuffix, "name of the dead messages of");
        if (tuning is not null)
            foreach (var named in tuning.NamedArguments) {
                var problem = named.Key switch {
                    "BatchSize" when !isBatch => "its handler takes one message at a time, so BatchSize has no effect; take a "
                                                 + $"Batch<{messageType.Name}>, or remove BatchSize",
                    "BatchSize" or "MaxAttempts" when named.Value.Value is not (int and > 0) => $"{named.Key} is not above zero",
                    _ => null
                };
                if (problem is not null) {
                    diagnostics.Add(DiagnosticInfo.Create(ConsumeQueueDescriptor, AttributeLocation(tuning, classDecl), handlerFqn, problem));
                    usable = false;
                    continue;
                }

                if (named.Key == "BatchSize") batchSize = (int)named.Value.Value!;
                if (named.Key == "MaxAttempts") maxAttempts = (int)named.Value.Value!;
            }

        if (!usable) return null;

        var messageFqn = message.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (!isBatch) batchSize = 1;
        // Its dead messages are messages of a queue of their own, with nothing of the key and no expiry.
        return isDead
            ? new QueueInfo(name + DeadSuffix, declared!.Aliases.Select(static alias => alias + DeadSuffix).ToImmutableArray(), messageFqn, name,
                isBatch, batchSize, maxAttempts, null, false, false, 0, null, LocationInfo.From(classDecl.Identifier.GetLocation()))
            : new QueueInfo(name, declared!.Aliases, messageFqn, null, isBatch, batchSize, maxAttempts, declared.KeyExpression, declared.InOrder,
                declared.ContinueAfterFailure, declared.OneWaitingValue, declared.ExpiresTicks, LocationInfo.From(location));

        bool CheckQueueName(string value, string what) {
            if (QueueNameProblem(messageType, value, what, location) is not { } problem) return true;

            diagnostics.Add(problem);
            return false;
        }

        static string Short(ITypeSymbol type) {
            return type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        }
    }

    /// <summary>What <c>[Queue]</c> of a message says, for its handler and for its consumer outside the application alike.</summary>
    internal sealed record QueueDeclaration(string Name, EquatableArray<string> Aliases, string? KeyExpression, bool InOrder,
        bool ContinueAfterFailure, int OneWaitingValue, long? ExpiresTicks);

    /// <summary>
    /// Reads <paramref name="queue"/>, the <c>[Queue]</c> of <paramref name="messageType"/>, or adds what is wrong with it
    /// (<c>ELQUE001</c>, <c>ELQUE003</c>) and returns <see langword="null"/>.
    /// </summary>
    internal static QueueDeclaration? ReadQueue(INamedTypeSymbol messageType, AttributeData queue, Location location, List<DiagnosticInfo> diagnostics) {
        if (queue.ConstructorArguments.Length == 0 || queue.ConstructorArguments[0].Value is not string name) return null;

        var aliases = ImmutableArray<string>.Empty;
        string? keyMember = null;
        var inOrder = false;
        var continues = false;
        var oneWaiting = 0;
        string? expiresText = null;
        foreach (var named in queue.NamedArguments)
            switch (named.Key) {
                case "Aliases" when named.Value.Kind == TypedConstantKind.Array:
                    aliases = named.Value.Values.Select(static alias => alias.Value as string ?? "").ToImmutableArray();
                    break;
                case "Key":
                    keyMember = named.Value.Value as string;
                    break;
                case "InOrder":
                    inOrder = named.Value.Value is true;
                    break;
                case "ContinueAfterFailure":
                    continues = named.Value.Value is true;
                    break;
                case "OneWaiting" when named.Value.Value is int value:
                    oneWaiting = value;
                    break;
                case "Expires":
                    expiresText = named.Value.Value as string;
                    break;
            }

        var usable = CheckQueueName(name, "name");
        foreach (var alias in aliases) usable &= CheckQueueName(alias, "alias");

        string? key = null;
        if (keyMember is not null) {
            key = MemberKeyExpression(messageType, keyMember);
            if (key is null)
                usable = KeyProblem(
                    $"'{keyMember}' is no readable member of a type a key can have; a key is a non-nullable string, Guid, integral "
                    + "type or enum, named with nameof (a key of several values is a computed property)");
            else
                key = "string.Concat(" + FormatStringLiteral(name + ":") + ", " + key + ")";
        }

        if (inOrder && keyMember is null)
            usable = KeyProblem("InOrder orders the messages of a key, and the queue has none; add Key, or remove InOrder");
        else if (continues && !inOrder)
            usable = KeyProblem("ContinueAfterFailure says what the messages behind a dead one do, and without InOrder none is behind "
                                + "another; add InOrder = true, or remove it");
        else if (inOrder && oneWaiting != 0)
            usable = KeyProblem("InOrder handles every message of the key, and OneWaiting keeps one in place of several; remove one of them");

        TimeSpan? expires = null;
        if (expiresText is not null) {
            expires = ParseDuration(expiresText.Trim());
            if (expires is not { Ticks: > 0 })
                usable = KeyProblem($"Expires '{expiresText}' is no time above zero; use a time span (\"01:00:00\") or a number with ms, s, m, h or d "
                                    + "(\"15m\")");
        }

        return usable ? new QueueDeclaration(name, aliases, key, inOrder, continues, oneWaiting, expires?.Ticks) : null;

        bool CheckQueueName(string value, string what) {
            if (QueueNameProblem(messageType, value, what, location) is not { } problem) return true;

            diagnostics.Add(problem);
            return false;
        }

        bool KeyProblem(string problem) {
            diagnostics.Add(DiagnosticInfo.Create(QueueKeyDescriptor, location,
                messageType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), name, problem));
            return false;
        }
    }

    private static DiagnosticInfo? QueueNameProblem(INamedTypeSymbol messageType, string value, string what, Location location) {
        return JobNameProblem(value) is { } problem
            ? DiagnosticInfo.Create(QueueNameDescriptor, location, messageType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), what, value,
                problem)
            : null;
    }

    /// <summary>The expression of a key's text from the member of <c>request</c>, or <see langword="null"/> when it cannot be one.</summary>
    internal static string? MemberKeyExpression(INamedTypeSymbol type, string member) {
        return FindKeyMember(type, member) switch {
            IPropertySymbol property => KeyExpression(property.Type, property.Name),
            IFieldSymbol field => KeyExpression(field.Type, field.Name),
            _ => null
        };
    }

    // ELQUE002: a name or former name whose messages more than one handler of the compilation takes, reported at each but
    // the first.
    private static void ReportDuplicateQueues(SourceProductionContext spc, EquatableArray<HandlerInfo> handlers) {
        var owners = new Dictionary<string, List<HandlerInfo>>(StringComparer.Ordinal);
        foreach (var handler in handlers.OrderBy(static h => h.HandlerFqn, StringComparer.Ordinal)) {
            if (handler.Queue is not { } queue)
                continue;

            foreach (var name in queue.Aliases.AsImmutableArray.Insert(0, queue.Name).Distinct()) {
                if (!owners.TryGetValue(name, out var list))
                    owners[name] = list = [];

                list.Add(handler);
            }
        }

        foreach (var entry in owners.OrderBy(static e => e.Key, StringComparer.Ordinal))
        foreach (var handler in entry.Value.Skip(1))
            spc.ReportDiagnostic(DiagnosticInfo
                .Create(DuplicateQueueDescriptor, handler.Queue!.Location, entry.Key,
                    string.Join(", ", entry.Value.Select(static h => h.HandlerName)))
                .ToDiagnostic());
    }

    // The stage that ends a queue's messages in the handler's transaction. A job is a message of a queue below it, and so is the
    // delivery of an event to its consumer (spec 0104), so their handlers have the stage too.
    private static void AppendMessageCompletionDecorator(StringBuilder sb, HandlerInfo handler, string indent) {
        if (handler.Queue is null && handler.Journal is null && handler.Job is not { RunsInTransaction: true } && handler.ConsumerKey is null
            && handler.Idempotent?.Owner is null)
            return;

        sb.AppendLine(
            $"{indent}if (sp.GetService<global::Elarion.Abstractions.Queues.IMessageContext>() is {{ }} __messageContext)");
        sb.AppendLine($"{indent}{{");
        sb.AppendLine(
            $"{indent}    handler = new global::Elarion.Pipeline.MessageCompletionDecorator<{handler.RequestFqn}, {handler.ResponseFqn}>(handler, __messageContext);");
        AppendPipelineStep(sb, indent + "    ", "global::Elarion.Pipeline.MessageCompletionDecorator<,>", true);
        sb.AppendLine($"{indent}}}");
    }

    /// <summary>The members of a descriptor that say what <c>[Queue]</c> does.</summary>
    internal static void AppendQueueRules(StringBuilder sb, string indent, string? keyOf, bool inOrder, bool continues, int oneWaiting,
        long? expiresTicks) {
        if (keyOf is not null) {
            sb.AppendLine($"{indent}KeyOf = {keyOf},");
            if (!inOrder)
                sb.AppendLine($"{indent}ExclusiveKeys = true,");
        }

        if (inOrder)
            sb.AppendLine($"{indent}InOrder = true,");
        if (continues)
            sb.AppendLine($"{indent}ContinueAfterFailure = true,");
        if (oneWaiting != 0)
            sb.AppendLine(
                $"{indent}OneWaiting = (global::Elarion.Abstractions.Queues.OneWaiting){oneWaiting.ToString(CultureInfo.InvariantCulture)},");
        if (expiresTicks is { } ticks)
            sb.AppendLine($"{indent}Expires = new global::System.TimeSpan({ticks.ToString(CultureInfo.InvariantCulture)}L),");
    }

    private static void AppendQueueMembers(StringBuilder sb, HandlerInfo handler) {
        if (handler.Queue is not { } queue)
            return;

        const string queues = "global::Elarion.Abstractions.Queues";
        const string json = "global::System.Text.Json";
        var message = queue.MessageFqn;
        // What the handler gets one of: the message, or the dead message around it.
        var item = queue.DeadOf is null ? message : $"{queues}.DeadMessage<{message}>";
        var typeInfo = $"({json}.Serialization.Metadata.JsonTypeInfo<{message}>)options.GetTypeInfo(typeof({message}))";

        sb.AppendLine();
        sb.AppendLine($"    internal static {queues}.QueueHandlerDescriptor __QueueDescriptor() => new()");
        sb.AppendLine("    {");
        sb.AppendLine($"        Name = {FormatStringLiteral(queue.Name)},");
        sb.AppendLine($"        Aliases = {FormatStringArray(queue.Aliases.AsImmutableArray)},");
        sb.AppendLine($"        BatchSize = {queue.BatchSize.ToString(CultureInfo.InvariantCulture)},");
        sb.AppendLine($"        MaxAttempts = {queue.MaxAttempts.ToString(CultureInfo.InvariantCulture)},");
        AppendQueueRules(sb, "        ", queue.KeyExpression is null ? null : "__QueueKey", queue.InOrder, queue.ContinueAfterFailure, queue.OneWaitingValue,
            queue.ExpiresTicks);
        if (queue.DeadOf is not null) {
            sb.AppendLine($"        DeadOf = {FormatStringLiteral(queue.DeadOf)},");
        }
        else {
            sb.AppendLine($"        MessageType = typeof({message}),");
            sb.AppendLine($"        Serialize = static (message, options) => {json}.JsonSerializer.Serialize(({message})message, {typeInfo}),");
        }

        sb.AppendLine("        OpenAsync = __QueueOpenAsync,");
        sb.AppendLine("        DispatchAsync = __QueueDispatchAsync,");
        sb.AppendLine("    };");
        if (queue.KeyExpression is not null) {
            sb.AppendLine();
            sb.AppendLine("    private static string __QueueKey(object message)");
            sb.AppendLine("    {");
            sb.AppendLine($"        var request = ({message})message;");
            sb.AppendLine($"        return {queue.KeyExpression};");
            sb.AppendLine("    }");
        }

        sb.AppendLine();
        sb.AppendLine("    private static global::System.Threading.Tasks.ValueTask<object> __QueueOpenAsync(");
        sb.AppendLine(
            $"        global::System.IServiceProvider services, global::System.Collections.Generic.IReadOnlyList<{queues}.StoredMessage> stored, global::System.Threading.CancellationToken ct)");
        sb.AppendLine("    {");
        sb.AppendLine(
            "        var options = services.GetRequiredService<global::Elarion.Abstractions.Serialization.IElarionJsonSerialization>().Options;");
        sb.AppendLine($"        var typeInfo = {typeInfo};");
        if (queue.IsBatch) {
            sb.AppendLine($"        var messages = new {item}[stored.Count];");
            sb.AppendLine("        var ids = new global::System.Guid[stored.Count];");
            sb.AppendLine("        for (var i = 0; i < messages.Length; i++)");
            sb.AppendLine("        {");
            sb.AppendLine("            messages[i] = __ReadMessage(stored[i].Body, typeInfo);");
            sb.AppendLine("            ids[i] = stored[i].Id;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        return new(new {handler.RequestFqn}(messages, ids));");
        }
        else {
            sb.AppendLine("        return new(__ReadMessage(stored[0].Body, typeInfo));");
        }

        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    private static {item} __ReadMessage(string stored, {json}.Serialization.Metadata.JsonTypeInfo<{message}> typeInfo) =>");
        if (queue.DeadOf is not null) {
            sb.AppendLine($"        {queues}.DeadMessageBody.Read(stored, typeInfo);");
        }
        else {
            sb.AppendLine($"        {json}.JsonSerializer.Deserialize(stored, typeInfo)");
            sb.AppendLine($"        ?? throw new {json}.JsonException({FormatStringLiteral($"A stored message of the queue '{queue.Name}' is null.")});");
        }

        sb.AppendLine();
        AppendDispatchMember(sb, handler, "__QueueDispatchAsync");
    }

    // Sends an opened request to the handler and answers its error, as the descriptor of a queue or a journal asks for it.
    private static void AppendDispatchMember(StringBuilder sb, HandlerInfo handler, string name) {
        var service = $"global::Elarion.Abstractions.IHandler<{handler.RequestFqn}, {handler.ResponseFqn}>";
        var resolve = handler.ConsumerKey is { } key
            ? $"GetRequiredKeyedService<{service}>({FormatStringLiteral(key)})"
            : $"GetRequiredService<{service}>()";
        sb.AppendLine(
            $"    private static async global::System.Threading.Tasks.ValueTask<global::Elarion.Abstractions.AppError?> {name}(");
        sb.AppendLine(
            "        global::System.IServiceProvider services, object request, global::System.Threading.CancellationToken ct)");
        sb.AppendLine("    {");
        sb.AppendLine(
            $"        var response = await services.{resolve}");
        sb.AppendLine($"            .HandleAsync(({handler.RequestFqn})request, ct).ConfigureAwait(false);");
        sb.AppendLine(
            "        return global::Elarion.Abstractions.ResultInspection.TryGetError(response, out var error) ? error : null;");
        sb.AppendLine("    }");
    }
}
