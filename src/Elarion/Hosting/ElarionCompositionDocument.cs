using System.Text.Encodings.Web;
using System.Text.Json;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Scheduling;
using Elarion.Features;
using Elarion.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Hosting;

/// <summary>
/// The composition document (ADR-0163): what a host composes, for the tool that deploys it. Written by the
/// application's <c>composition</c> command (<c>dotnet run -- composition</c>, or <c>./MyApp composition</c> on the
/// published application) as <c>elarion-composition.json</c>: the application, the database kind it names, every
/// composed module with its assemblies and versions, dependencies, switch, schema, the database it and its parts are
/// written for, required ports and who implements
/// them, extension points and their contributions, the capabilities its handlers use and whether the host provides
/// them, operations on the wire, permissions and flags, and the host's recurring work: its jobs, the jobs that run on a
/// schedule, and its node timers.
/// </summary>
/// <remarks>
/// <para>
/// The document is read from the host's registrations without building a provider, so writing it touches no
/// infrastructure. What the build knows (assemblies, versions, dependencies, switches, schemas, ports) comes from the
/// description the generated composition registers, for every composed module, switched off or not. What
/// registrations add (implementations, contributions, permissions, flags, jobs, timers) is what the configuration the
/// command runs with composes: a module that configuration switches off is listed as off, with its build facts and
/// without its registrations.
/// </para>
/// <para>
/// The output is deterministic: modules in initialization order, every list sorted ordinally, LF line endings. It
/// names no connection string, setting value or secret.
/// </para>
/// </remarks>
public static class ElarionCompositionDocument {
    /// <summary>The document's file name, written to the content root by default.</summary>
    public const string FileName = "elarion-composition.json";

    /// <summary>The version of the document's format; a reader refuses a format it does not know.</summary>
    public const int Format = 1;

    /// <summary>Whether <paramref name="services"/> are the registrations of a host composed with <c>AddElarion</c>.</summary>
    /// <param name="services">The host's registrations.</param>
    public static bool IsComposed(IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        return Description(services) is not null;
    }

    /// <summary>Writes the composition document of the host whose registrations <paramref name="services"/> holds.</summary>
    /// <param name="services">The host's registrations, after <c>AddElarion</c>.</param>
    /// <param name="configuration">The configuration that decides which switchable modules are on.</param>
    /// <param name="output">Where the UTF-8 JSON goes.</param>
    /// <exception cref="InvalidOperationException">The host was not composed with <c>AddElarion</c>.</exception>
    public static void Write(IServiceCollection services, IConfiguration configuration, Stream output) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(output);

        var description = Description(services) ?? throw new InvalidOperationException(
            "The host is not composed with builder.AddElarion(…), so there is no composition to describe.");

        // A file for tools, never embedded in HTML: '+' in a version stays '+'.
        using var json = new Utf8JsonWriter(output, new JsonWriterOptions {
            Indented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        json.WriteStartObject();
        json.WriteNumber("format", Format);
        json.WritePropertyName("application");
        WriteAssembly(json, description.Application);
        json.WriteString("database", description.Database?.ToString());

        json.WriteStartArray("modules");
        foreach (var module in description.Modules)
            WriteModule(json, module, services, configuration);
        json.WriteEndArray();

        // What the host could name in [assembly: OptInModules] and does not (ADR-0317), so nobody looks for a missing page.
        json.WriteStartArray("availableModules");
        foreach (var module in description.AvailableModules.OrderBy(static m => m.Name, StringComparer.Ordinal)) {
            json.WriteStartObject();
            json.WriteString("name", module.Name);
            json.WritePropertyName("assembly");
            WriteAssembly(json, module.Assembly);
            json.WriteEndObject();
        }

        json.WriteEndArray();

        // A job runs on one node of the cluster, a schedule enqueues it by the clock, and a node timer runs on every node
        // (spec 0069): what a deployment tool needs to know before it scales the host out.
        var jobs = Instances<JobDescriptor>(services).ToList();
        WriteStrings(json, "jobs", jobs.Select(static job => job.Name));
        WriteStrings(json, "schedules", jobs.Where(static job => job.Schedule is not null).Select(static job => job.Name));
        WriteStrings(json, "nodeTimers", Instances<NodeTimerDescriptor>(services).Select(static timer => timer.Name));
        json.WriteEndObject();
        json.Flush();
        output.WriteByte((byte)'\n');
    }

    private static void WriteModule(Utf8JsonWriter json, ElarionComposedModule module, IServiceCollection services,
        IConfiguration configuration) {
        json.WriteStartObject();
        json.WriteString("name", module.Name);
        json.WritePropertyName("assembly");
        WriteAssembly(json, module.Assembly);
        json.WritePropertyName("contracts");
        if (module.Contracts is null)
            json.WriteNullValue();
        else
            WriteAssembly(json, module.Contracts);

        json.WriteStartArray("parts");
        foreach (var part in module.Parts.OrderBy(static p => p.Name, StringComparer.Ordinal)) {
            json.WriteStartObject();
            json.WriteString("name", part.Name);
            json.WriteString("version", part.Version);
            json.WriteString("database", part.Database?.ToString());
            json.WriteEndObject();
        }

        json.WriteEndArray();

        WriteStrings(json, "dependsOn", module.DependsOn);
        json.WriteBoolean("switchable", module.IsSwitchable);
        json.WriteString("switch", module.IsSwitchable ? $"Modules:{module.Name}:Enabled" : null);
        json.WriteBoolean("enabled", !module.IsSwitchable || ModuleSwitches.IsEnabled(configuration, module.Name));
        json.WriteString("schema", module.Schema);
        json.WriteString("database", module.Database?.ToString());
        json.WriteStartArray("databaseParts");
        foreach (var part in module.DatabaseParts.OrderBy(static p => p.Database)) {
            json.WriteStartObject();
            json.WriteString("database", part.Database.ToString());
            json.WriteString("assembly", part.Assembly);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        WriteStrings(json, "reads", module.Reads);
        WriteStrings(json, "optionalReads", module.OptionalReads);
        WriteStrings(json, "readSurface", module.ReadSurface);

        json.WriteStartArray("requiredPorts");
        foreach (var port in Ports(module.Name, module.RequiredPorts, services, required: true))
            WritePort(json, port, "implementations", services);
        json.WriteEndArray();

        json.WriteStartArray("extensionPoints");
        foreach (var point in Ports(module.Name, module.ExtensionPoints, services, required: false))
            WritePort(json, point, "contributions", services);
        json.WriteEndArray();

        // The providers the module's handlers need from the host (spec 0055), as the start check reads them.
        json.WriteStartArray("capabilities");
        foreach (var requirement in ElarionHostRequirements.All(services)
                     .Where(r => r.Kind == ElarionHostRequirementKind.Capability
                                 && string.Equals(r.Module, module.Name, StringComparison.Ordinal))
                     .OrderBy(static r => r.Capability.ToString(), StringComparer.Ordinal)) {
            json.WriteStartObject();
            json.WriteString("capability", requirement.Capability.ToString());
            json.WriteString("service", Display(requirement.Service));
            WriteStrings(json, "handlers", requirement.Handlers);
            json.WriteBoolean("provided", requirement.IsProvided);
            json.WriteEndObject();
        }

        json.WriteEndArray();

        WriteStrings(json, "operations", module.Operations);

        var catalog = Instances<PermissionCatalogModule>(services)
            .Where(entry => string.Equals(entry.Module, module.Name, StringComparison.Ordinal))
            .ToList();
        WriteStrings(json, "permissions", catalog.SelectMany(static entry => entry.Permissions)
            .Select(static entry => entry.Permission));
        WriteStrings(json, "roles", catalog.SelectMany(static entry => entry.Roles));
        WriteStrings(json, "flags", Instances<FeatureFlagRegistration>(services)
            .Where(flag => string.Equals(flag.Descriptor.Module, module.Name, StringComparison.Ordinal))
            .Select(static flag => flag.Descriptor.Name));
        json.WriteEndObject();
    }

    // The module's ports: those the build describes, and its module-internal ports (ADR-0209), which the host cannot
    // name and the module's own registrations declare, so they are listed while the module is switched on.
    private static IEnumerable<Type> Ports(string module, IReadOnlyList<Type> described, IServiceCollection services,
        bool required) {
        return described
            .Concat(Instances<ElarionPort>(services)
                .Where(port => port.IsRequired == required && string.Equals(port.Module, module, StringComparison.Ordinal))
                .Select(static port => port.Type))
            .Distinct()
            .OrderBy(Display, StringComparer.Ordinal);
    }

    // A port and what the registrations give it: the implementations of a required port, the contributions to an
    // extension point. A keyed registration does not count, as in the composition's check (ADR-0153).
    private static void WritePort(Utf8JsonWriter json, Type port, string implementations, IServiceCollection services) {
        json.WriteStartObject();
        json.WriteString("type", Display(port));
        json.WriteStartArray(implementations);
        foreach (var descriptor in services)
            if (descriptor.ServiceType == port && !descriptor.IsKeyedService)
                json.WriteStringValue(Implementation(descriptor));
        json.WriteEndArray();
        json.WriteEndObject();
    }

    private static string Implementation(ServiceDescriptor descriptor) {
        if (descriptor.ImplementationType is { } type)
            return Display(type);

        if (descriptor.ImplementationInstance is { } instance)
            return Display(instance.GetType());

        return "a factory";
    }

    private static void WriteAssembly(Utf8JsonWriter json, ElarionComposedAssembly assembly) {
        json.WriteStartObject();
        json.WriteString("name", assembly.Name);
        json.WriteString("version", assembly.Version);
        json.WriteEndObject();
    }

    private static void WriteStrings(Utf8JsonWriter json, string name, IEnumerable<string> values) {
        json.WriteStartArray(name);
        foreach (var value in values.Distinct(StringComparer.Ordinal).OrderBy(static v => v, StringComparer.Ordinal))
            json.WriteStringValue(value);
        json.WriteEndArray();
    }

    private static string Display(Type type) {
        return (type.FullName ?? type.Name).Replace('+', '.');
    }

    private static ElarionCompositionDescription? Description(IServiceCollection services) {
        return Instances<ElarionCompositionDescription>(services).LastOrDefault();
    }

    private static IEnumerable<T> Instances<T>(IServiceCollection services) where T : class {
        foreach (var descriptor in services)
            if (descriptor.ServiceType == typeof(T) && !descriptor.IsKeyedService &&
                descriptor.ImplementationInstance is T instance)
                yield return instance;
    }
}
