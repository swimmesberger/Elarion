using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Elarion.Tests.EntityFrameworkCore;

/// <summary>
/// The EF Core adapter is a closed list of features (ADR-0303). The project check of <c>tools/check_repo.py</c> sees a new
/// reference to EF Core, but not a new feature in a package that may have one, so this test compares the public surface of
/// the adapter, and the diagnostics of its generators, with a committed file.
/// </summary>
public sealed class AdapterSurfaceTests {
    private const string Committed = "adapter-surface.txt";

    /// <summary>The assemblies of the adapter and the bulk verbs, which follow the same rule.</summary>
    private static readonly string[] Assemblies = [
        "Elarion.Auditing.EntityFrameworkCore",
        "Elarion.Authorization.EntityFrameworkCore",
        "Elarion.EntityFrameworkCore",
        "Elarion.EntityFrameworkCore.BulkOperations",
        "Elarion.EntityFrameworkCore.Design",
        "Elarion.EntityFrameworkCore.Identity",
        "Elarion.EntityFrameworkCore.UnitOfWork",
        "Elarion.Migrations.EntityFrameworkCore",
    ];

    private static readonly string[] Generators = [
        "Elarion.EntityFrameworkCore.Generators",
        "Elarion.EntityFrameworkCore.Identity.Generators",
    ];

    [Fact]
    public void Spec0152_FR017_ThePublicSurfaceOfTheAdapterIsTheCommittedOne() {
        var actual = Assemblies.SelectMany(SurfaceOf).Concat(Generators.SelectMany(DiagnosticsOf))
            .Order(StringComparer.Ordinal).ToArray();
        var committed = File.ReadAllLines(Path.Combine(FolderOfTheTest(), Committed));

        Difference(committed, actual).Should().BeNull();
    }

    [Fact]
    public void Spec0152_FR018_AnAddedMemberIsNamedWithTheDecisionRecord() {
        var message = Difference(["Elarion.A : class"], ["Elarion.A : class", "Elarion.A.Added() : void"]);

        message.Should().Contain("+ Elarion.A.Added() : void").And.Contain("ADR-0303")
            .And.Contain("an extension needs a decision record");
    }

    /// <summary>What differs, in words a contributor can act on, or <see langword="null"/>.</summary>
    private static string? Difference(IReadOnlyCollection<string> committed, IReadOnlyCollection<string> actual) {
        if (committed.SequenceEqual(actual))
            return null;

        var added = actual.Except(committed).Select(line => $"  + {line}").ToArray();
        var removed = committed.Except(actual).Select(line => $"  - {line}").ToArray();
        var written = Path.Combine(AppContext.BaseDirectory, Committed);
        File.WriteAllLines(written, actual);
        return "The public surface of the EF Core adapter is not the one of tests/Elarion.Tests/EntityFrameworkCore/"
            + $"{Committed}. EF Core is an adapter with a closed list of features (ADR-0303): an extension needs a decision "
            + $"record. For a removal, or an extension that has one, copy {written} over the committed file.{Environment.NewLine}"
            + string.Join(Environment.NewLine, [.. added, .. removed]);
    }

    private static IEnumerable<string> SurfaceOf(string assembly) {
        foreach (var type in Assembly.Load(assembly).GetExportedTypes().Where(IsWritten)) {
            yield return $"{Name(type)} : {KindOf(type)}";
            foreach (var member in type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                                   | BindingFlags.Static | BindingFlags.DeclaredOnly)) {
                if (Describe(member) is { } line)
                    yield return $"{Name(type)}.{line}";
            }
        }
    }

    // The descriptors are private to their analyzers and generators, so the fields are read, not the public surface.
    private static IEnumerable<string> DiagnosticsOf(string assembly) =>
        Assembly.Load(assembly).GetTypes()
            .SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            .Where(field => field.FieldType == typeof(DiagnosticDescriptor))
            .Select(field => $"diagnostic {((DiagnosticDescriptor)field.GetValue(null)!).Id}")
            .Distinct();

    private static string? Describe(MemberInfo member) {
        if (!IsWritten(member))
            return null;

        return member switch {
            ConstructorInfo { IsStatic: false } constructor when IsVisible(constructor) =>
                $"ctor({Parameters(constructor)})",
            MethodInfo { IsSpecialName: false } method when IsVisible(method) =>
                $"{method.Name}{Arguments(method.GetGenericArguments())}({Parameters(method)}) : {Name(method.ReturnType)}",
            PropertyInfo property when property.GetAccessors(nonPublic: true).Any(IsVisible) =>
                $"{property.Name} {{ {Accessors(property)} }} : {Name(property.PropertyType)}",
            FieldInfo { IsSpecialName: false } field when field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly =>
                $"{field.Name} : {Name(field.FieldType)}",
            EventInfo @event when IsVisible(@event.AddMethod!) => $"{@event.Name} : event {Name(@event.EventHandlerType!)}",
            _ => null,
        };
    }

    private static string Accessors(PropertyInfo property) =>
        string.Join(' ', property.GetAccessors(nonPublic: true).Where(IsVisible)
            .Select(accessor => accessor == property.GetMethod ? "get;" : "set;"));

    // What the compiler adds to records and extension members has names or a mark no source has.
    private static bool IsWritten(MemberInfo member) =>
        !member.Name.Contains('<', StringComparison.Ordinal)
        && (member is Type || !member.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false));

    private static bool IsVisible(MethodBase method) => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly;

    private static string KindOf(Type type) => type switch {
        { IsInterface: true } => "interface",
        { IsEnum: true } => "enum",
        { IsValueType: true } => "struct",
        _ when typeof(Delegate).IsAssignableFrom(type) => "delegate",
        { IsAbstract: true, IsSealed: true } => "static class",
        _ => "class",
    };

    private static string Parameters(MethodBase method) =>
        string.Join(", ", method.GetParameters().Select(parameter => $"{Name(parameter.ParameterType)} {parameter.Name}"));

    private static string Arguments(Type[] arguments) =>
        arguments.Length == 0 ? "" : $"<{string.Join(", ", arguments.Select(Name))}>";

    private static string Name(Type type) {
        if (type.IsGenericParameter)
            return type.Name;
        if (type.IsByRef)
            return $"ref {Name(type.GetElementType()!)}";
        if (type.IsArray)
            return $"{Name(type.GetElementType()!)}[]";
        if (type == typeof(void))
            return "void";

        var name = type.IsNested ? $"{Name(type.DeclaringType!)}.{type.Name}" : $"{type.Namespace}.{type.Name}";
        var mark = name.LastIndexOf('`');
        return type.IsGenericType && mark >= 0 ? $"{name[..mark]}{Arguments(type.GetGenericArguments())}" : name;
    }

    private static string FolderOfTheTest() {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent) {
            if (File.Exists(Path.Combine(folder.FullName, "Elarion.slnx")))
                return Path.Combine(folder.FullName, "tests", "Elarion.Tests", "EntityFrameworkCore");
        }

        throw new InvalidOperationException("The tests run outside the repository.");
    }
}
