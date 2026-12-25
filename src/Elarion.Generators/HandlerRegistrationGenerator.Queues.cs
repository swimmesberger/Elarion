using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

// [Queue] (ADR-0268): the handler of a queue's message, alone or as a Batch<T>, gets a unit of work of its own as a command
// does, the completion stage directly inside it, and a QueueHandlerDescriptor in its module's registration.
public sealed partial class HandlerRegistrationGenerator {
    internal const string QueueAttributeMetadataName = "Elarion.Abstractions.Queues.QueueAttribute";
    private const string ConsumeQueueAttributeMetadataName = "Elarion.Abstractions.Queues.ConsumeQueueAttribute";
    private const string BatchDisplay = "Elarion.Abstractions.Queues.Batch<T>";
    private const int DefaultMaxAttempts = 10;
    private const int DefaultBatchSize = 100;

    // The handler of a queue as the generator emits it: the name and former names, the message type, whether the handler
    // takes a batch, and its tuning.
    internal sealed record QueueInfo(
        string Name,
        EquatableArray<string> Aliases,
        string MessageFqn,
        bool IsBatch,
        int BatchSize,
        int MaxAttempts);

    /// <summary>The message a request carries: the <c>T</c> of a <c>Batch&lt;T&gt;</c>, or the request itself.</summary>
    internal static ITypeSymbol MessageOf(ITypeSymbol requestType) {
        return requestType is INamedTypeSymbol { IsGenericType: true } batch
               && batch.OriginalDefinition.ToDisplayString() == BatchDisplay
            ? batch.TypeArguments[0]
            : requestType;
    }

    private static QueueInfo? ParseQueue(INamedTypeSymbol classSymbol, ITypeSymbol requestType) {
        var message = MessageOf(requestType);
        if (message is not INamedTypeSymbol messageType
            || FindAttribute(messageType, QueueAttributeMetadataName) is not { } queue
            || queue.ConstructorArguments.Length == 0
            || queue.ConstructorArguments[0].Value is not string name)
            return null;

        var aliases = ImmutableArray<string>.Empty;
        foreach (var named in queue.NamedArguments)
            if (named.Key == "Aliases" && named.Value.Kind == TypedConstantKind.Array)
                aliases = named.Value.Values.Select(static alias => alias.Value as string ?? "").ToImmutableArray();

        var batchSize = DefaultBatchSize;
        var maxAttempts = DefaultMaxAttempts;
        if (FindAttribute(classSymbol, ConsumeQueueAttributeMetadataName) is { } tuning)
            foreach (var named in tuning.NamedArguments)
                switch (named.Key) {
                    case "BatchSize" when named.Value.Value is int value:
                        batchSize = value;
                        break;
                    case "MaxAttempts" when named.Value.Value is int value:
                        maxAttempts = value;
                        break;
                }

        var isBatch = !SymbolEqualityComparer.Default.Equals(message, requestType);
        return new QueueInfo(name, aliases, message.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), isBatch,
            isBatch ? batchSize : 1, maxAttempts);
    }

    // The stage that ends a queue's messages in the handler's transaction. A job is a message of a queue below it, so its
    // handler has the stage too.
    private static void AppendMessageCompletionDecorator(StringBuilder sb, HandlerInfo handler, string indent) {
        if (handler.Queue is null && handler.Job is not { RunsInTransaction: true })
            return;

        sb.AppendLine(
            $"{indent}if (sp.GetService<global::Elarion.Abstractions.Queues.IMessageContext>() is {{ }} __messageContext)");
        sb.AppendLine($"{indent}{{");
        sb.AppendLine(
            $"{indent}    handler = new global::Elarion.Pipeline.MessageCompletionDecorator<{handler.RequestFqn}, {handler.ResponseFqn}>(handler, __messageContext);");
        AppendPipelineStep(sb, indent + "    ", "global::Elarion.Pipeline.MessageCompletionDecorator<,>", true);
        sb.AppendLine($"{indent}}}");
    }

    private static void AppendQueueMembers(StringBuilder sb, HandlerInfo handler) {
        if (handler.Queue is not { } queue)
            return;

        const string queues = "global::Elarion.Abstractions.Queues";
        const string json = "global::System.Text.Json";
        var message = queue.MessageFqn;
        var typeInfo = $"({json}.Serialization.Metadata.JsonTypeInfo<{message}>)options.GetTypeInfo(typeof({message}))";

        sb.AppendLine();
        sb.AppendLine($"    internal static {queues}.QueueHandlerDescriptor __QueueDescriptor() => new()");
        sb.AppendLine("    {");
        sb.AppendLine($"        Name = {FormatStringLiteral(queue.Name)},");
        sb.AppendLine($"        Aliases = {FormatStringArray(queue.Aliases.AsImmutableArray)},");
        sb.AppendLine($"        BatchSize = {queue.BatchSize.ToString(CultureInfo.InvariantCulture)},");
        sb.AppendLine($"        MaxAttempts = {queue.MaxAttempts.ToString(CultureInfo.InvariantCulture)},");
        sb.AppendLine($"        MessageType = typeof({message}),");
        sb.AppendLine($"        Serialize = static (message, options) => {json}.JsonSerializer.Serialize(({message})message, {typeInfo}),");
        sb.AppendLine("        OpenAsync = __QueueOpenAsync,");
        sb.AppendLine("        DispatchAsync = __QueueDispatchAsync,");
        sb.AppendLine("    };");
        sb.AppendLine();
        sb.AppendLine("    private static global::System.Threading.Tasks.ValueTask<object> __QueueOpenAsync(");
        sb.AppendLine(
            $"        global::System.IServiceProvider services, global::System.Collections.Generic.IReadOnlyList<{queues}.StoredMessage> stored, global::System.Threading.CancellationToken ct)");
        sb.AppendLine("    {");
        sb.AppendLine(
            "        var options = services.GetRequiredService<global::Elarion.Abstractions.Serialization.IElarionJsonSerialization>().Options;");
        sb.AppendLine($"        var typeInfo = {typeInfo};");
        if (queue.IsBatch) {
            sb.AppendLine($"        var messages = new {message}[stored.Count];");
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
        sb.AppendLine($"    private static {message} __ReadMessage(string stored, {json}.Serialization.Metadata.JsonTypeInfo<{message}> typeInfo) =>");
        sb.AppendLine($"        {json}.JsonSerializer.Deserialize(stored, typeInfo)");
        sb.AppendLine($"        ?? throw new {json}.JsonException({FormatStringLiteral($"A stored message of the queue '{queue.Name}' is null.")});");
        sb.AppendLine();
        sb.AppendLine(
            "    private static async global::System.Threading.Tasks.ValueTask<global::Elarion.Abstractions.AppError?> __QueueDispatchAsync(");
        sb.AppendLine(
            "        global::System.IServiceProvider services, object request, global::System.Threading.CancellationToken ct)");
        sb.AppendLine("    {");
        sb.AppendLine(
            $"        var response = await services.GetRequiredService<global::Elarion.Abstractions.IHandler<{handler.RequestFqn}, {handler.ResponseFqn}>>()");
        sb.AppendLine($"            .HandleAsync(({handler.RequestFqn})request, ct).ConfigureAwait(false);");
        sb.AppendLine(
            "        return global::Elarion.Abstractions.ResultInspection.TryGetError(response, out var error) ? error : null;");
        sb.AppendLine("    }");
    }
}
