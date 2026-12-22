using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

// [Exclusive] (ADR-0156): what excludes a command, read at build time into a function over the request that returns the
// keys of its advisory locks, and the exclusive stage that takes them inside the command's unit of work. Also the check
// of section 4.9 of the concurrency proposal: a lock taken in a handler without a unit of work of its own.
public sealed partial class HandlerRegistrationGenerator {
    private const string ExclusiveAttributeMetadataName = "Elarion.Abstractions.Pipeline.ExclusiveAttribute";
    private const string RowLockModeMetadataName = "Elarion.Abstractions.Coordination.RowLockMode";
    private const string ReservedLockScopePrefix = "elarion.";

    // The keys of an exclusive command as the generator emits them: the constant ones as texts, ordered and without
    // duplicates, and an expression per key a request member gives, which builds its text.
    internal sealed record ExclusiveInfo(
        EquatableArray<string> ConstantKeys,
        EquatableArray<string> KeyExpressions);

    private static readonly DiagnosticDescriptor ExclusiveWithoutUnitOfWorkDescriptor = new(
        "ELTX004",
        "[Exclusive] on a handler without a unit of work of its own",
        "Handler '{0}' declares [Exclusive], but it runs without a unit of work of its own: {1}; the lock would end with "
        + "its own statement and exclude nothing. Remove the attribute.",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ExclusiveScopeDescriptor = new(
        "ELTX005",
        "[Exclusive] scope cannot be used",
        "Handler '{0}' declares [Exclusive(\"{1}\")]: {2}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ExclusiveMemberNotFoundDescriptor = new(
        "ELTX006",
        "[Exclusive] key member is not a member of the request",
        "Handler '{0}' declares the exclusive key member '{1}', but the request '{2}' has no readable instance property or "
        + "field of that name; name it with nameof(Command.Member)",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ExclusiveMemberTypeDescriptor = new(
        "ELTX007",
        "[Exclusive] key member cannot be a key",
        "Handler '{0}' declares the exclusive key member '{1}' of type '{2}'; a key is a non-nullable string, Guid, "
        + "integral type or enum",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ExclusiveScopeNamesMemberDescriptor = new(
        "ELTX008",
        "[Exclusive] scope names a member of the request",
        "Handler '{0}' declares [Exclusive(\"{1}\")], whose only argument is the scope, and the request has a member of "
        + "that name; every command of the handler runs alone. To exclude per value of the member, name a scope first: "
        + "[Exclusive(\"scope\", nameof(Command.{1}))].",
        "Elarion.Generators",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor LockWithoutUnitOfWorkDescriptor = new(
        "ELTX009",
        "A lock in a handler without a unit of work of its own",
        "Handler '{0}' takes a lock ({1}), but it runs without a unit of work of its own: {2}; the lock is refused at run "
        + "time unless a caller's transaction is open. Make the handler a command with a transaction, or open one around "
        + "the lock.",
        "Elarion.Generators",
        DiagnosticSeverity.Warning,
        true);

    // The lock APIs of the SQL session and the EF Core context (ADR-0087, ADR-0151); a row lock on the SQL tier is a find
    // by key with a RowLockMode argument, which the SQL generator writes and this generator cannot bind.
    private static readonly ImmutableHashSet<string> LockMethodNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "AdvisoryLockAsync", "TryAdvisoryLockAsync", "AdvisoryLockAllAsync", "LockRowAsync", "LockRowsAsync");

    // A handler that calls one of these opens a transaction of its own, so its locks are its business.
    private static readonly ImmutableHashSet<string> TransactionMethodNames = ImmutableHashSet.Create(
        StringComparer.Ordinal, "BeginAsync", "BeginTransactionAsync", "BeginTransaction");

    /// <summary>Whether the handler class declares <c>[Exclusive]</c>.</summary>
    private static bool HasExclusive(INamedTypeSymbol classSymbol) {
        foreach (var attribute in classSymbol.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == ExclusiveAttributeMetadataName)
                return true;

        return false;
    }

    /// <summary>
    /// Reads every <c>[Exclusive]</c> of the handler class into the keys of its locks. Returns <see langword="null"/>
    /// when there is none, or when one is misplaced (<c>ELTX004</c>) or unusable (<c>ELTX005</c>–<c>ELTX007</c>).
    /// </summary>
    private static ExclusiveInfo? ParseExclusive(
        ClassDeclarationSyntax classDecl,
        INamedTypeSymbol classSymbol,
        ITypeSymbol requestType,
        string handlerFqn,
        bool ownsUnitOfWork,
        bool isEventConsumer,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        var constants = new SortedSet<string>(StringComparer.Ordinal);
        var expressions = new List<string>();
        var found = false;
        var valid = true;
        foreach (var attribute in classSymbol.GetAttributes()) {
            if (attribute.AttributeClass?.ToDisplayString() != ExclusiveAttributeMetadataName)
                continue;

            found = true;
            var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()
                           ?? classDecl.Identifier.GetLocation();
            if (!ownsUnitOfWork) {
                var reason = HasNoTransaction(classSymbol)
                    ? "it declares [NoTransaction]"
                    : isEventConsumer
                        ? "a domain-event consumer runs in the transaction of the command that published its event"
                        : "only a command has one (a query runs without a transaction)";
                diagnostics.Add(DiagnosticInfo.Create(ExclusiveWithoutUnitOfWorkDescriptor, location, handlerFqn, reason));
                valid = false;
                continue;
            }

            if (attribute.ConstructorArguments.Length != 2)
                continue;

            var scope = attribute.ConstructorArguments[0].Value as string;
            if (ScopeProblem(scope) is { } problem) {
                diagnostics.Add(DiagnosticInfo.Create(ExclusiveScopeDescriptor, location, handlerFqn, scope ?? "", problem));
                valid = false;
                continue;
            }

            var members = attribute.ConstructorArguments[1].Kind == TypedConstantKind.Array
                ? attribute.ConstructorArguments[1].Values
                : ImmutableArray<TypedConstant>.Empty;
            var prefix = scope + ":";
            if (members.IsEmpty) {
                if (FindKeyMember(requestType, scope!) is not null)
                    diagnostics.Add(DiagnosticInfo.Create(ExclusiveScopeNamesMemberDescriptor, location, handlerFqn, scope!));

                constants.Add(prefix);
                continue;
            }

            foreach (var constant in members) {
                if (constant.Value is not string name)
                    continue;

                if (FindKeyMember(requestType, name) is not { } member) {
                    diagnostics.Add(DiagnosticInfo.Create(
                        ExclusiveMemberNotFoundDescriptor, location, handlerFqn, name,
                        requestType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)));
                    valid = false;
                    continue;
                }

                var memberType = member switch {
                    IPropertySymbol property => property.Type,
                    IFieldSymbol field => field.Type,
                    _ => null
                };
                if (memberType is null || KeyExpression(memberType, member.Name) is not { } key) {
                    diagnostics.Add(DiagnosticInfo.Create(
                        ExclusiveMemberTypeDescriptor, location, handlerFqn, name,
                        memberType?.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat) ?? "?"));
                    valid = false;
                    continue;
                }

                var expression = "string.Concat(" + FormatStringLiteral(prefix) + ", " + key + ")";
                if (!expressions.Contains(expression))
                    expressions.Add(expression);
            }
        }

        if (!found || !valid)
            return null;

        return new ExclusiveInfo(constants.ToImmutableArray(), expressions.ToImmutableArray());
    }

    /// <summary>Why <paramref name="scope"/> cannot name a lock, or <see langword="null"/> when it can.</summary>
    private static string? ScopeProblem(string? scope) {
        if (string.IsNullOrEmpty(scope))
            return "the scope is empty; name what is serialized (\"settlement\")";

        if (scope!.IndexOf(':') >= 0)
            return "a scope must not contain ':', which separates the scope from the key";

        return scope.StartsWith(ReservedLockScopePrefix, StringComparison.Ordinal)
            ? "scopes starting with 'elarion.' are reserved for the framework"
            : null;
    }

    /// <summary>A readable instance property or field of the request (or a base type) named <paramref name="name"/>.</summary>
    internal static ISymbol? FindKeyMember(ITypeSymbol requestType, string name) {
        for (var current = requestType; current is not null; current = current.BaseType)
            foreach (var member in current.GetMembers(name)) {
                if (member.IsStatic || !IsReadableFromGeneratedCode(member.DeclaredAccessibility))
                    continue;

                switch (member) {
                    case IPropertySymbol { IsIndexer: false, GetMethod: { } getter }
                        when IsReadableFromGeneratedCode(getter.DeclaredAccessibility):
                    case IFieldSymbol:
                        return member;
                }
            }

        return null;
    }

    // The generated pipeline lives in the handler's assembly, so a public or internal member is readable.
    private static bool IsReadableFromGeneratedCode(Accessibility accessibility) {
        return accessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;
    }

    /// <summary>The expression that turns the member into the text of its key, or <see langword="null"/> for a type that cannot be one.</summary>
    private static string? KeyExpression(ITypeSymbol type, string memberName) {
        var access = "request.@" + memberName;
        const string keys = "global::Elarion.Pipeline.ExclusiveLocks.Key";
        if (type.SpecialType == SpecialType.System_String)
            return type.NullableAnnotation == NullableAnnotation.Annotated
                ? null
                : keys + "(" + access + ", " + FormatStringLiteral(memberName) + ")";

        if (type.ToDisplayString() == "System.Guid")
            return keys + "(" + access + ")";

        if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying })
            return IntegralCast(underlying.SpecialType) is { } enumCast ? keys + "((" + enumCast + ")" + access + ")" : null;

        return IntegralCast(type.SpecialType) is { } cast ? keys + "((" + cast + ")" + access + ")" : null;
    }

    private static string? IntegralCast(SpecialType type) {
        return type switch {
            SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64
                or SpecialType.System_Byte or SpecialType.System_UInt16 or SpecialType.System_UInt32 => "long",
            SpecialType.System_UInt64 => "ulong",
            _ => null
        };
    }

    /// <summary>
    /// The check of section 4.9 (ADR-0156): a call of a lock API in the class of a handler that runs without a unit of
    /// work of its own, reported as <c>ELTX009</c> unless the class opens a transaction itself. Static detection goes as
    /// far as the handler's own class (every partial declaration of it); a lock taken in a service it calls is not seen.
    /// </summary>
    private static void CheckLocksWithoutUnitOfWork(
        INamedTypeSymbol classSymbol,
        Compilation compilation,
        string handlerFqn,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics,
        CancellationToken ct) {
        var rowLockMode = compilation.GetTypeByMetadataName(RowLockModeMetadataName);
        var locks = new List<(Location Location, string Call)>();
        foreach (var reference in classSymbol.DeclaringSyntaxReferences) {
            var node = reference.GetSyntax(ct);
            SemanticModel? model = null;
            foreach (var invocation in node.DescendantNodes().OfType<InvocationExpressionSyntax>()) {
                var name = invocation.Expression switch {
                    MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
                    IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                    GenericNameSyntax generic => generic.Identifier.ValueText,
                    _ => null
                };
                if (name is null)
                    continue;

                if (TransactionMethodNames.Contains(name))
                    return;

                if (LockMethodNames.Contains(name)) {
                    locks.Add((invocation.GetLocation(), name));
                    continue;
                }

                if (rowLockMode is null || invocation.ArgumentList.Arguments.Count == 0)
                    continue;

                model ??= compilation.GetSemanticModel(node.SyntaxTree);
                foreach (var argument in invocation.ArgumentList.Arguments)
                    if (SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(argument.Expression, ct).Type, rowLockMode)) {
                        locks.Add((invocation.GetLocation(), name + " with a RowLockMode"));
                        break;
                    }
            }
        }

        if (locks.Count == 0)
            return;

        var reason = HasNoTransaction(classSymbol)
            ? "it declares [NoTransaction]"
            : "a query runs without a transaction";
        foreach (var (location, call) in locks)
            diagnostics.Add(DiagnosticInfo.Create(LockWithoutUnitOfWorkDescriptor, location, handlerFqn, call, reason));
    }

    // The exclusive stage (ADR-0156): directly inside the stage that owns the command's unit of work, outside the Inner
    // slot, so the lock is the first statement of the transaction.
    private static void AppendExclusiveDecorator(StringBuilder sb, HandlerInfo handler) {
        if (handler.Exclusive is null)
            return;

        sb.AppendLine(
            $"                handler = new global::Elarion.Pipeline.ExclusiveDecorator<{handler.RequestFqn}, {handler.ResponseFqn}>(");
        sb.AppendLine("                    handler,");
        sb.AppendLine("                    sp.GetService<global::Elarion.Abstractions.Pipeline.IUnitOfWork>(),");
        sb.AppendLine("                    __ExclusiveKeys,");
        // Under the transaction stage the transaction's lock timeout bounds the wait; under idempotency, whose claim
        // leaves the database's own setting behind, the declared or the host's lock timeout bounds it.
        sb.AppendLine(handler.HasTransaction
            ? "                    null);"
            : handler.Transaction?.LockTimeoutMilliseconds is { } ms
                ? $"                    global::System.TimeSpan.FromMilliseconds({ms.ToString(CultureInfo.InvariantCulture)}));"
                : "                    (sp.GetService<global::Elarion.Pipeline.TransactionOptions>() ?? global::Elarion.Pipeline.TransactionOptions.Default).LockTimeout);");
        AppendPipelineStep(sb, "                ", "global::Elarion.Pipeline.ExclusiveDecorator<,>", false);
    }

    // The function over the request that returns the texts of the keys, ordered and without duplicates.
    private static void AppendExclusiveKeys(StringBuilder sb, HandlerInfo handler) {
        if (handler.Exclusive is not { } exclusive)
            return;

        const string listType = "global::System.Collections.Generic.IReadOnlyList<string>";
        sb.AppendLine();
        if (exclusive.KeyExpressions.IsEmpty) {
            // Constant keys only: ordered at build time, one array for every call.
            sb.AppendLine(
                $"    private static readonly string[] __exclusiveKeys = {FormatStringArray(exclusive.ConstantKeys.AsImmutableArray)};");
            sb.AppendLine();
            sb.AppendLine($"    private static {listType} __ExclusiveKeys({handler.RequestFqn} request) => __exclusiveKeys;");
            return;
        }

        sb.AppendLine($"    private static {listType} __ExclusiveKeys({handler.RequestFqn} request) =>");
        sb.AppendLine("        global::Elarion.Pipeline.ExclusiveLocks.Order(new string[]");
        sb.AppendLine("        {");
        foreach (var constant in exclusive.ConstantKeys)
            sb.AppendLine($"            {FormatStringLiteral(constant)},");
        foreach (var expression in exclusive.KeyExpressions)
            sb.AppendLine($"            {expression},");
        sb.AppendLine("        });");
    }
}
