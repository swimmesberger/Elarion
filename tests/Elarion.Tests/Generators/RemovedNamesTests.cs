using System.Reflection;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Spec 0086, FR-030 and FR-035, spec 0088, FR-018 and FR-019, and spec 0089, FR-021 to FR-023: the names these changes removed are gone, with nothing
/// standing in for them. The
/// diagnostics are read from the descriptors the generators report with, the types from every Elarion package this test
/// suite loads.
/// </summary>
public sealed class RemovedNamesTests {
    [Fact]
    public void Spec0086_FR030_TheDiagnosticsELAUTH017AndELAUTH018_DoNotExist() {
        var ids = Descriptors().Select(static descriptor => descriptor.Id).ToHashSet(StringComparer.Ordinal);

        ids.Should().Contain("ELAUTH019", "the generators' descriptors are found");
        ids.Should().NotContain("ELAUTH017").And.NotContain("ELAUTH018");
    }

    [Fact]
    public void Spec0086_FR035_TheRemovedAttributesAndTypes_AreNoTypeOfAnyElarionPackage() {
        string[] removed = ["HandlerAttribute", "HandlerTransports", "McpHandlerAttribute", "ApplicationOnlyAttribute"];

        var types = ElarionPackageTypes();

        types.Should().Contain(static type => type.FullName == "Elarion.Abstractions.OperationAttribute",
            "the packages' types are found");
        types.Where(type => removed.Contains(type.Name, StringComparer.Ordinal))
            .Select(static type => type.FullName).Should().BeEmpty();
    }

    [Fact]
    public void Spec0088_FR018_FR019_TheApplicationCallAndItsStages_AreNoTypeOfAnyElarionPackage() {
        string[] removed = [
            "ApplicationCall", "ApplicationCallGuardDecorator`2", "ApplicationCallThrowingGuardDecorator`2",
            "StreamApplicationCallGuardDecorator`2", "ApplicationCallDecorator`2", "StreamApplicationCallDecorator`2"
        ];

        var types = ElarionPackageTypes();

        types.Should().Contain(static type => type.FullName == "Elarion.Abstractions.IOperation`2",
            "the packages' types are found");
        types.Where(type => removed.Contains(type.Name, StringComparer.Ordinal))
            .Select(static type => type.FullName).Should().BeEmpty();
    }

    [Fact]
    public void Spec0089_FR023_TheDiagnosticsELMOD028AndELSG021_DoNotExist() {
        var ids = Descriptors().Select(static descriptor => descriptor.Id).ToHashSet(StringComparer.Ordinal);

        ids.Should().Contain("ELMOD029", "the generators' descriptors are found");
        ids.Should().NotContain("ELMOD028").And.NotContain("ELSG021");
    }

    [Fact]
    public void Spec0089_FR022_ModuleCodeAndWhatItWasEnteredBy_AreNoTypeOfAnyElarionPackage() {
        string[] removed = [
            "ModuleCode", "ModuleCodeTracking", "ModuleCodeDecorator`2", "StreamModuleCodeDecorator`2", "ModuleHostedService",
            "ModuleContractServiceDescriptor", "ModuleCodeMetadata", "ISqlSessionRoles"
        ];

        var types = ElarionPackageTypes();

        types.Should().Contain(static type => type.FullName == "Elarion.Sql.ISqlSession", "the packages' types are found");
        types.Where(type => removed.Contains(type.Name, StringComparer.Ordinal))
            .Select(static type => type.FullName).Should().BeEmpty();
    }

    [Fact]
    public void Spec0089_FR021_EnforceModuleBoundariesAndItsOptions_AreNoNameOfAnyElarionPackage() {
        var types = ElarionPackageTypes();

        types.Should().Contain(static type => type.FullName == "Elarion.Sql.PostgreSql.PostgreSqlModuleRoleOptions",
            "the packages' types are found");
        types.Where(static type => type.Name == "PostgreSqlModuleBoundaryOptions").Select(static type => type.FullName)
            .Should().BeEmpty();
        types.SelectMany(static type => type.GetMethods(
                BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(static method => method.Name == "EnforceModuleBoundaries")
            .Select(static method => method.DeclaringType!.FullName + "." + method.Name).Should().BeEmpty();
    }

    // A name that is replaced is deleted, not kept for its message ("Remove, do not deprecate", AGENTS.md). The compiler
    // itself marks a ref struct with the attribute, so those do not count.
    [Fact]
    public void NoTypeOrMemberOfAnyElarionPackage_IsObsolete() {
        var types = ElarionPackageTypes();

        types.Should().Contain(static type => type.FullName == "Elarion.Abstractions.OperationAttribute",
            "the packages' types are found");
        types.Where(static type => !type.IsByRefLike).SelectMany(static type => type.GetMembers(
                    BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(static member => member.MemberType is not (MemberTypes.Constructor or MemberTypes.NestedType))
                .Append(type))
            .Where(static member => member.CustomAttributes.Any(
                static attribute => attribute.AttributeType == typeof(ObsoleteAttribute)))
            .Select(static member => $"{member.DeclaringType?.FullName}.{member.Name}").Should().BeEmpty();
    }

    private static IEnumerable<DiagnosticDescriptor> Descriptors() {
        return typeof(AppModuleDiscoveryGenerator).Assembly.GetTypes()
            .Where(static type => !type.ContainsGenericParameters)
            .SelectMany(static type => type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Where(static field => field.FieldType == typeof(DiagnosticDescriptor))
            .Select(static field => (DiagnosticDescriptor)field.GetValue(null)!);
    }

    // The packages are the Elarion assemblies beside the test suite, its own and the benchmarks' excepted.
    private static List<Type> ElarionPackageTypes() {
        var types = new List<Type>();
        foreach (var path in ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)) {
            var file = Path.GetFileNameWithoutExtension(path);
            if (file != "Elarion" && !file.StartsWith("Elarion.", StringComparison.Ordinal)) continue;
            if (file.StartsWith("Elarion.Tests", StringComparison.Ordinal)
                || file.StartsWith("Elarion.Benchmarks", StringComparison.Ordinal)) continue;

            var assembly = Assembly.Load(AssemblyName.GetAssemblyName(path));
            try {
                types.AddRange(assembly.GetExportedTypes());
            }
            catch (ReflectionTypeLoadException partial) {
                types.AddRange(partial.Types.OfType<Type>().Where(static type => type.IsPublic || type.IsNestedPublic));
            }
        }

        return types;
    }
}
