using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// A registration extension lives in the namespace of the type it extends (ADR-0189), so a host calls it with the
/// usings the SDK adds implicitly, and the move makes no two calls ambiguous.
/// </summary>
public sealed class RegistrationNamespaceTests {
    private const string DependencyInjection = "Microsoft.Extensions.DependencyInjection";
    private const string Hosting = "Microsoft.Extensions.Hosting";
    private const string AspNetCoreBuilder = "Microsoft.AspNetCore.Builder";

    // The host-facing types a registration extends, and the namespace its extension class belongs in.
    private static readonly Dictionary<string, string> HostFacing = new(StringComparer.Ordinal) {
        ["Microsoft.Extensions.DependencyInjection.IServiceCollection"] = DependencyInjection,
        ["Microsoft.Extensions.DependencyInjection.IGrpcServerBuilder"] = DependencyInjection,
        ["Microsoft.AspNetCore.Authentication.AuthenticationBuilder"] = DependencyInjection,
        ["Microsoft.Extensions.Hosting.IHostApplicationBuilder"] = Hosting,
        ["Elarion.Abstractions.Hosting.IElarionBuilder"] = Hosting,
        ["Microsoft.AspNetCore.Builder.IApplicationBuilder"] = AspNetCoreBuilder,
        ["Microsoft.AspNetCore.Builder.WebApplication"] = AspNetCoreBuilder,
        ["Microsoft.AspNetCore.Routing.IEndpointRouteBuilder"] = AspNetCoreBuilder,
        ["Microsoft.AspNetCore.Builder.IEndpointConventionBuilder"] = AspNetCoreBuilder,
    };

    // Classes that extend a host-facing type and stay in their feature namespace, with the reason.
    private static readonly Dictionary<string, string> Exempt = new(StringComparer.Ordinal) {
        // The composition itself: generated code calls it, a host does not.
        ["Elarion.Hosting.ElarionComposition"] = "composition",
        // A result helper whose one extension decorates an endpoint convention.
        ["Elarion.AspNetCore.ElarionHttpResults"] = "result helper",
        // The tenant stores are the SQL tier's tenancy, left to its own change.
        ["Elarion.Sql.Tenancy.TenantStoreServiceCollectionExtensions"] = "SQL-tier tenancy",
        ["Elarion.Sql.PostgreSql.PostgreSqlTenantStoreServiceCollectionExtensions"] = "SQL-tier tenancy",
        ["Elarion.Sql.Sqlite.SqliteTenantStoreServiceCollectionExtensions"] = "SQL-tier tenancy",
    };

    [Fact]
    public void EveryRegistrationExtension_LivesInTheNamespaceOfTheTypeItExtends() {
        var misplaced = ExtensionClasses()
            .Where(type => !Exempt.ContainsKey(type.FullName!))
            .Where(type => !IsGeneratedModuleWiring(type))
            .Select(type => (Type: type, Namespaces: HostNamespaces(type)))
            .Where(entry => entry.Namespaces.Count > 0)
            .Where(entry => entry.Namespaces.Count > 1 || entry.Namespaces.Single() != entry.Type.Namespace)
            .Select(entry => $"{entry.Type.FullName} -> {string.Join(", ", entry.Namespaces)}")
            .ToList();

        string.Join(Environment.NewLine, misplaced).Should().BeEmpty();
    }

    [Fact]
    public void NoTwoRegistrationExtensions_InOneNamespace_ShareASignature() {
        var duplicates = ExtensionClasses()
            .Where(type => type.Namespace is DependencyInjection or Hosting or AspNetCoreBuilder)
            .SelectMany(type => ExtensionMethods(type).Select(method => (Type: type, Method: method)))
            .GroupBy(entry => $"{entry.Type.Namespace}.{entry.Method.Name}`{entry.Method.GetGenericArguments().Length}("
                + string.Join(", ", entry.Method.GetParameters().Select(p => p.ParameterType.ToString())) + ")")
            .Where(group => group.Select(entry => entry.Type).Distinct().Count() > 1)
            .Select(group => $"{group.Key}: {string.Join(", ", group.Select(entry => entry.Type.FullName).Distinct())}")
            .ToList();

        string.Join(Environment.NewLine, duplicates).Should().BeEmpty();
    }

    // A framework package that ships a module (the Agents module, ADR-0207; the Jobs module, spec 0082; the Devices module, spec 0120) carries the
    // wiring the generator emits for any module, in the module's namespace: a host's generated composition calls it, a
    // host does not.
    private static bool IsGeneratedModuleWiring(Type type) {
        return (type.Name.EndsWith("Registration", StringComparison.Ordinal) ||
                type.Name.EndsWith("HandlerExtensions", StringComparison.Ordinal) ||
                type.Name.EndsWith("PermissionCatalogExtensions", StringComparison.Ordinal) ||
                type.Name.EndsWith("ClientEventExtensions", StringComparison.Ordinal) ||
                type.Name.EndsWith("AuthorizationPolicyExtensions", StringComparison.Ordinal))
               && (type.Assembly.GetExportedTypes().Any(candidate => candidate.Namespace == type.Namespace &&
                       candidate.IsDefined(typeof(Elarion.Abstractions.Modules.AppModuleAttribute), false))
                   // A part of a module (Elarion.Workflows carries one of the Jobs module): the whole assembly is the part.
                   || type.Assembly.IsDefined(typeof(Elarion.Abstractions.Modules.ModulePartAttribute), false));
    }

    private static IEnumerable<Type> ExtensionClasses() =>
        ElarionAssemblies()
            .SelectMany(assembly => assembly.GetExportedTypes())
            .Where(type => type is { IsAbstract: true, IsSealed: true, IsNested: false })
            .Where(type => ExtensionMethods(type).Any());

    private static IEnumerable<MethodInfo> ExtensionMethods(Type type) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => method.IsDefined(typeof(ExtensionAttribute), false));

    // The namespaces a class's extensions call for; empty when one of them extends a type that is not host-facing,
    // which keeps the class in its feature namespace.
    private static IReadOnlyList<string> HostNamespaces(Type type) {
        var namespaces = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var method in ExtensionMethods(type)) {
            var receiver = method.GetParameters()[0].ParameterType;
            var candidates = receiver.IsGenericParameter ? receiver.GetGenericParameterConstraints() : [receiver];
            var target = candidates
                .Select(candidate => candidate.FullName is { } name && HostFacing.TryGetValue(name, out var ns) ? ns : null)
                .FirstOrDefault(ns => ns is not null);
            if (target is null) return [];
            namespaces.Add(target);
        }

        return [.. namespaces];
    }

    private static IEnumerable<Assembly> ElarionAssemblies() =>
        Directory.EnumerateFiles(AppContext.BaseDirectory, "Elarion.*.dll")
            .Append(Path.Combine(AppContext.BaseDirectory, "Elarion.dll"))
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => name is not null && !name.Contains("Generators", StringComparison.Ordinal)
                && !name.StartsWith("Elarion.Tests", StringComparison.Ordinal))
            .Select(name => Assembly.Load(new AssemblyName(name!)));
}
