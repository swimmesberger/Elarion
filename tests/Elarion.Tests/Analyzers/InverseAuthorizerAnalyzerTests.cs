using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.EntityFrameworkCore.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// Covers ELAUTH011 (<see cref="InverseAuthorizerAnalyzer"/>, spec 0061): a rule passed to <c>WhereAuthorizedFor</c>
/// or <c>WhereAuthorizedForAll</c> that contains <c>From</c>, <c>When</c> or an authorizer without an inverse is
/// reported at build time, wherever in the compilation the rule is composed, while an invertible rule, a rule the
/// analyzer cannot follow and a part under <c>ForOperations</c> stay quiet.
/// </summary>
public sealed class InverseAuthorizerAnalyzerTests {
    private const string Preamble =
        """
        using System;
        using System.Linq;
        using System.Linq.Expressions;
        using Elarion.Abstractions.Authorization;
        using Elarion.EntityFrameworkCore.Authorization;
        using Elarion.Abstractions.Identity;

        namespace Sample;

        public sealed class Mailbox {
            public Guid Id { get; set; }
            public Guid? OwnerUserId { get; set; }
            public bool EveryoneReads { get; set; }
            public bool EveryoneSends { get; set; }
        }

        """;

    private const string Call =
        """

        public static class Readers {
            public static IQueryable<Guid> Of(IQueryable<Guid> users, IQueryable<Mailbox> rows, IPrincipalDirectory<Guid> directory)
                => users.WhereAuthorizedFor(rows, Rules.Rule, directory);
        }
        """;

    [Fact]
    public async Task Flags_AFromInsideAComposedField() {
        var diagnostics = await AnalyzeAsync(
            """
            public static class Rules {
                public static readonly IQueryAuthorizer<Mailbox> Rule = QueryAuthorizers.AnyOf(
                    QueryAuthorizers.Rows<Mailbox>(m => m.EveryoneReads),
                    QueryAuthorizers.From<Mailbox>((user, operation) => m => m.OwnerUserId != null));
            }
            """ + Call);

        var flagged = diagnostics.Should().ContainSingle().Subject;
        flagged.Id.Should().Be("ELAUTH011");
        flagged.Severity.Should().Be(DiagnosticSeverity.Warning);
        flagged.GetMessage().Should().Contain("'QueryAuthorizers.From'").And.Contain("'WhereAuthorizedFor' throws");
        Text(flagged.Location).Should().Be("Rules.Rule");
        Text(flagged.AdditionalLocations.Should().ContainSingle().Subject).Should().StartWith("QueryAuthorizers.From");
    }

    [Fact]
    public async Task Flags_AWhenStatedInAHelperAndPassedAsAnArgument() {
        // The shape of a rule built per right: a helper composes the parts, a caller hands one in.
        var diagnostics = await AnalyzeAsync(
            """
            public static class Rules {
                public static readonly IQueryAuthorizer<Mailbox> Rule = Granting(m => m.EveryoneReads, Gate(Opaque()));

                private static IQueryAuthorizer<Mailbox> Granting(Expression<Func<Mailbox, bool>> everyone, IQueryAuthorizer<Mailbox> extra) {
                    var rows = QueryAuthorizers.Rows(everyone);
                    return QueryAuthorizers.AllOf(QueryAuthorizers.RequireUserId<Mailbox, Guid>(), QueryAuthorizers.AnyOf(rows, extra));
                }

                private static IQueryAuthorizer<Mailbox> Gate(IQueryAuthorizer<Mailbox> then) =>
                    QueryAuthorizers.WhenPermission("emails.read", then);

                private static IQueryAuthorizer<Mailbox> Opaque() =>
                    QueryAuthorizers.When(user => user.IsAuthenticated, QueryAuthorizers.Unrestricted<Mailbox>());
            }
            """ + Call);

        diagnostics.Should().ContainSingle().Which.GetMessage().Should().Contain("'QueryAuthorizers.When'");
    }

    [Fact]
    public async Task Flags_WhereAuthorizedForAll_AndAnAuthorizerTypeWithoutAnInverse() {
        var diagnostics = await AnalyzeAsync(
            """
            public sealed class Handwritten : IQueryAuthorizer<Mailbox> {
                public Expression<Func<Mailbox, bool>>? GetFilter(ICurrentUser user, ResourceOperation operation) => null;
            }

            public static class Rules {
                public static IQueryAuthorizer<Mailbox> Rule { get; } =
                    QueryAuthorizers.AnyOf(QueryAuthorizers.Rows<Mailbox>(m => m.EveryoneReads), new Handwritten());
            }

            public static class Readers {
                public static IQueryable<Guid> Of(IQueryable<Guid> users, IQueryable<Mailbox> rows, IPrincipalDirectory<Guid> directory)
                    => users.WhereAuthorizedForAll(rows, Rules.Rule, directory);
            }
            """);

        var message = diagnostics.Should().ContainSingle().Subject.GetMessage();
        message.Should().Contain("'Handwritten', which does not implement IPrincipalQueryAuthorizer<T>")
            .And.Contain("'WhereAuthorizedForAll' throws");
    }

    [Fact]
    public async Task Flags_ALocalAssignedOnce() {
        var diagnostics = await AnalyzeAsync(
            """
            public static class Readers {
                public static IQueryable<Guid> Of(IQueryable<Guid> users, IQueryable<Mailbox> rows, IPrincipalDirectory<Guid> directory) {
                    var rule = QueryAuthorizers.From<Mailbox>((user, operation) => null);
                    return users.WhereAuthorizedFor(rows, rule, directory);
                }
            }
            """);

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELAUTH011");
    }

    [Fact]
    public async Task Ignores_AnInvertibleRule() {
        var diagnostics = await AnalyzeAsync(
            """
            public static class Rules {
                public static readonly IQueryAuthorizer<Mailbox> Rule = Granting(m => m.EveryoneReads);

                private static IQueryAuthorizer<Mailbox> Granting(Expression<Func<Mailbox, bool>> everyone) =>
                    QueryAuthorizers.AllOf(
                        QueryAuthorizers.RequireUserId<Mailbox, Guid>(),
                        QueryAuthorizers.WhenPermission("emails.read", QueryAuthorizers.AnyOf(
                            QueryAuthorizers.Rows(everyone),
                            QueryAuthorizers.UnlessClaim("act", QueryAuthorizers.ForUser<Mailbox, Guid>((m, userId) => m.OwnerUserId == userId)),
                            QueryAuthorizers.WhenRole("Admin", QueryAuthorizers.Unrestricted<Mailbox>()))));
            }
            """ + Call);

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task Ignores_AnOpaquePartUnderForOperations() {
        // Its inverse consults the part only for the listed operations, which the analyzer cannot know at the call.
        var diagnostics = await AnalyzeAsync(
            """
            public static class Rules {
                public static readonly IQueryAuthorizer<Mailbox> Rule = QueryAuthorizers.AnyOf(
                    QueryAuthorizers.Rows<Mailbox>(m => m.EveryoneReads),
                    QueryAuthorizers.ForOperations(
                        QueryAuthorizers.From<Mailbox>((user, operation) => null), ResourceOperation.Delete));
            }
            """ + Call);

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task Ignores_ARuleItCannotFollow() {
        var diagnostics = await AnalyzeAsync(
            """
            public static class Rules {
                public static IQueryAuthorizer<Mailbox> Rule = QueryAuthorizers.From<Mailbox>((user, operation) => null);
            }

            public static class Readers {
                public static IQueryable<Guid> Of(
                    IQueryable<Guid> users, IQueryable<Mailbox> rows, IPrincipalDirectory<Guid> directory, IQueryAuthorizer<Mailbox> injected) {
                    var reassigned = QueryAuthorizers.From<Mailbox>((user, operation) => null);
                    reassigned = injected;
                    return users.WhereAuthorizedFor(rows, injected, directory)
                        .Concat(users.WhereAuthorizedFor(rows, reassigned, directory))
                        .Concat(users.WhereAuthorizedFor(rows, Rules.Rule, directory));
                }
            }
            """);

        // A parameter, a local assigned twice and a field that is not readonly may hold anything at run time.
        diagnostics.Should().BeEmpty();
    }

    private static string Text(Location location)
        => location.SourceTree!.GetText(TestContext.Current.CancellationToken).ToString(location.SourceSpan);

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source) {
        var syntaxTree = CSharpSyntaxTree.ParseText(Preamble + source, new CSharpParseOptions(LanguageVersion.Preview));
        var compilation = CSharpCompilation.Create(
            "InverseAuthorizerAnalyzerTests",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        var withAnalyzers = compilation.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(new InverseAuthorizerAnalyzer()));
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();

        return trustedPlatformAssemblies!
            .Split(Path.PathSeparator)
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}
