using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

// [Transaction] (ADR-0147): what a command declares about its unit of work, read at build time and passed to the owner
// of the unit of work (the transaction stage or the idempotency stage) as a constant, so nothing reads it at run time.
public sealed partial class HandlerRegistrationGenerator {
    private const string TransactionAttributeMetadataName = "Elarion.Abstractions.Pipeline.TransactionAttribute";

    // The declaration as the generator emits it: the isolation level as its numeric value, the lock timeout in
    // milliseconds (0 waits without limit), the repeated runs; null where the attribute leaves the host's default.
    internal sealed record TransactionDeclarationInfo(
        int? IsolationLevel,
        long? LockTimeoutMilliseconds,
        int? Retries);

    private static readonly DiagnosticDescriptor TransactionWithoutUnitOfWorkDescriptor = new(
        "ELTX001",
        "[Transaction] on a handler without a unit of work of its own",
        "Handler '{0}' declares [Transaction], but it runs without a unit of work of its own: {1}; "
        + "remove the attribute",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor TransactionLockTimeoutFormatDescriptor = new(
        "ELTX002",
        "[Transaction] lock timeout cannot be read",
        "Handler '{0}' declares [Transaction(LockTimeout = \"{1}\")]; write a whole number with the unit ms, s or min "
        + "(\"500ms\", \"2s\", \"1min\"), or \"0\" to wait without a limit",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor TransactionLockTimeoutUnderIdempotencyDescriptor = new(
        "ELTX003",
        "[Transaction] lock timeout has no effect under idempotency",
        "Handler '{0}' declares a LockTimeout in [Transaction], but its unit of work belongs to the idempotency stage, "
        + "whose claim sets the lock timeout of the transaction; remove LockTimeout (the isolation level and Retries "
        + "still apply)",
        "Elarion.Generators",
        DiagnosticSeverity.Warning,
        true);

    /// <summary>
    /// Reads <c>[Transaction]</c> from the handler class. Returns <see langword="null"/> when it is absent, or when it is
    /// misplaced (<c>ELTX001</c>) or unreadable (<c>ELTX002</c>).
    /// </summary>
    private static TransactionDeclarationInfo? ParseTransaction(
        ClassDeclarationSyntax classDecl,
        INamedTypeSymbol classSymbol,
        string handlerFqn,
        bool hasTransaction,
        bool hasIdempotency,
        bool hasExclusive,
        bool isInboxed,
        System.Collections.Immutable.ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        AttributeData? attribute = null;
        foreach (var candidate in classSymbol.GetAttributes())
            if (candidate.AttributeClass?.ToDisplayString() == TransactionAttributeMetadataName) {
                attribute = candidate;
                break;
            }

        if (attribute is null)
            return null;

        var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()
                       ?? classDecl.Identifier.GetLocation();
        if (!hasTransaction && !hasIdempotency) {
            var reason = HasNoTransaction(classSymbol)
                ? "it declares [NoTransaction]"
                : "only a command or an integration-event consumer has one (a query runs without a transaction, a "
                  + "domain-event consumer in the transaction of the command that published its event)";
            diagnostics.Add(DiagnosticInfo.Create(TransactionWithoutUnitOfWorkDescriptor, location, handlerFqn, reason));
            return null;
        }

        int? isolation = attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is int level
            ? level
            : null;
        long? lockTimeout = null;
        int? retries = null;
        foreach (var named in attribute.NamedArguments)
            switch (named.Key) {
                case "LockTimeout" when named.Value.Value is string text:
                    if (!TryParseLockTimeout(text, out var milliseconds)) {
                        diagnostics.Add(DiagnosticInfo.Create(
                            TransactionLockTimeoutFormatDescriptor, location, handlerFqn, text));
                        return null;
                    }

                    lockTimeout = milliseconds;
                    break;
                case "Retries" when named.Value.Value is int value && value >= 0:
                    retries = value;
                    break;
            }

        // Under idempotency the lock timeout of an exclusive command bounds the wait of the exclusive stage (ADR-0156),
        // which takes its locks after the claim; without [Exclusive] it would apply to nothing. A consumer of an
        // integration event keeps it: where its delivery is a job, the transaction stage runs it (spec 0104, FR-003).
        if (hasIdempotency && !isInboxed && lockTimeout is not null && !hasExclusive) {
            diagnostics.Add(DiagnosticInfo.Create(TransactionLockTimeoutUnderIdempotencyDescriptor, location, handlerFqn));
            lockTimeout = null;
        }

        return new TransactionDeclarationInfo(isolation, lockTimeout, retries);
    }

    /// <summary>Reads <c>"0"</c>, or a whole number with the unit <c>ms</c>, <c>s</c> or <c>min</c>, as milliseconds.</summary>
    private static bool TryParseLockTimeout(string text, out long milliseconds) {
        milliseconds = 0;
        if (text == "0")
            return true;

        var (unit, factor) = text.EndsWith("ms", StringComparison.Ordinal) ? ("ms", 1L)
            : text.EndsWith("min", StringComparison.Ordinal) ? ("min", 60_000L)
            : text.EndsWith("s", StringComparison.Ordinal) ? ("s", 1_000L)
            : (null, 0L);
        if (unit is null)
            return false;

        var number = text.Substring(0, text.Length - unit.Length);
        if (number.Length == 0 || number.Length > 10)
            return false;

        foreach (var c in number)
            if (c is < '0' or > '9')
                return false;

        milliseconds = long.Parse(number, NumberStyles.None, CultureInfo.InvariantCulture) * factor;
        return milliseconds <= int.MaxValue;
    }

    /// <summary>The <c>TransactionDeclaration</c> constructor call for the owner of the unit of work.</summary>
    private static string TransactionDeclarationExpression(TransactionDeclarationInfo? declaration) {
        if (declaration is null)
            return "default";

        var sb = new StringBuilder("new global::Elarion.Pipeline.TransactionDeclaration(");
        sb.Append(declaration.IsolationLevel is { } level
            ? "(global::System.Data.IsolationLevel)" + level.ToString(CultureInfo.InvariantCulture)
            : "null");
        sb.Append(", ");
        sb.Append(declaration.LockTimeoutMilliseconds is { } ms
            ? "global::System.TimeSpan.FromMilliseconds(" + ms.ToString(CultureInfo.InvariantCulture) + ")"
            : "null");
        sb.Append(", ");
        sb.Append(declaration.Retries is { } retries ? retries.ToString(CultureInfo.InvariantCulture) : "null");
        sb.Append(')');
        return sb.ToString();
    }
}
