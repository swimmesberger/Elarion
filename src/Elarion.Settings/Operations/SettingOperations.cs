using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Stores;
using Elarion.Fields;
using Elarion.Settings.InProcess;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Settings.Operations;

/// <summary>Lists the settings.</summary>
public sealed record ListSettings : IQuery {
    /// <summary>A text the key or the description holds, whatever its case; <see langword="null"/> for every setting.</summary>
    [Description("A text the key or the description of the settings holds; leave it out for every setting.")]
    public string? Search { get; init; }
}

/// <summary>Sets one setting.</summary>
public sealed record SetSetting : ICommand {
    /// <summary>The setting's key.</summary>
    [Description("The key of the setting, such as mail:retries.")]
    public required string Key { get; init; }

    /// <summary>The new value, as JSON of the setting's type.</summary>
    [Description("The new value, as JSON of the kind the setting's field states.")]
    public required JsonElement Value { get; init; }

    /// <summary>The version the caller saw (<see cref="SettingInfo.Version"/>); 0 when no value was stored.</summary>
    [Description("The version of the setting as settings.list answered it, 0 when no value is stored. The call is refused when the setting was changed since.")]
    public required int Version { get; init; }
}

/// <summary>Resets one setting.</summary>
public sealed record ResetSetting : ICommand {
    /// <summary>The setting's key.</summary>
    [Description("The key of the setting, such as mail:retries.")]
    public required string Key { get; init; }

    /// <summary>The version the caller saw (<see cref="SettingInfo.Version"/>); 0 when no value was stored.</summary>
    [Description("The version of the setting as settings.list answered it, 0 when no value is stored. The call is refused when the setting was changed since.")]
    public required int Version { get; init; }
}

/// <summary>The settings, by module and key.</summary>
public sealed record SettingList {
    /// <summary>The settings; those of the application itself come first.</summary>
    public required IReadOnlyList<SettingInfo> Settings { get; init; }
}

/// <summary>Who changes a setting. Written to JSON by its member name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SettingAccess>))]
public enum SettingAccess {
    /// <summary>The operations of the module change it.</summary>
    Editable,

    /// <summary>The deployment pins it: its configuration key holds the value until the deployment removes it.</summary>
    Pinned,

    /// <summary>An operation of the module that declares it changes it, and no other.</summary>
    ModuleOnly
}

/// <summary>One setting with the value in force.</summary>
public sealed record SettingInfo {
    /// <summary>The setting's key.</summary>
    public required string Key { get; init; }

    /// <summary>The module that declares the setting; <see langword="null"/> for one of the application itself.</summary>
    public string? Module { get; init; }

    /// <summary>What the setting is for, as its declaration says it; <see langword="null"/> without one.</summary>
    public string? Description { get; init; }

    /// <summary>What a form asks for: the kind of the value, its limits, its choices and a record's members.</summary>
    public required ValueField Field { get; init; }

    /// <summary>Whether the value is a secret, which no answer holds.</summary>
    public required bool IsSecret { get; init; }

    /// <summary>Whether <c>settings.set</c> and <c>settings.reset</c> change the setting, and if not, who does.</summary>
    public required SettingAccess Access { get; init; }

    /// <summary>Where the value in force comes from.</summary>
    public required SettingSource Source { get; init; }

    /// <summary>
    /// The value in force; <see langword="null"/> when there is none, when it cannot be read (<see cref="UnreadableReason"/>)
    /// and for a secret.
    /// </summary>
    public JsonElement? Value { get; init; }

    /// <summary>Whether a value is in force that is not the declared default, or a default is declared; a secret says it here alone.</summary>
    public required bool HasValue { get; init; }

    /// <summary>The version a change names: that of the stored value, 0 when none is stored.</summary>
    public required int Version { get; init; }

    /// <summary>When the stored value was written; <see langword="null"/> when none is in force.</summary>
    public DateTimeOffset? ChangedAt { get; init; }

    /// <summary>The configuration key of the deployment's value, when that one is in force.</summary>
    public string? ConfigurationKey { get; init; }

    /// <summary>The environment variable of <see cref="ConfigurationKey"/>.</summary>
    public string? EnvironmentVariable { get; init; }

    /// <summary>
    /// Whether the value in force breaks a limit of the field. It was stored before the limit, or the deployment set it; it
    /// stays in force, and a change must keep the limits.
    /// </summary>
    public required bool IsOutOfLimits { get; init; }

    /// <summary>
    /// Why the stored or deployed value cannot be read, without a part of it; <see langword="null"/> when it can. Setting a new
    /// value repairs a stored one.
    /// </summary>
    public string? UnreadableReason { get; init; }
}

/// <summary>
/// Lists the settings the application's modules declare for the whole application, with the value in force and where it comes
/// from. A secret says whether it is set, and never its value.
/// </summary>
[Operation(SettingsModule.List, Transports = SettingsModule.Transports)]
[Description("Lists the application's settings by module and key, each with its description, the kind and limits of its value, the value in force, where it comes from and its version. A secret says whether it is set, never its value.")]
[ProducesError(SettingsErrors.ApplicationWide, ErrorKind.Forbidden)]
[ProducesError(SettingsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class ListSettingsHandler(ISettingsManager settings, ISettingDefinitionCatalog catalog, IServiceProvider services)
    : IHandler<ListSettings, Result<SettingList>> {
    /// <inheritdoc />
    public async ValueTask<Result<SettingList>> HandleAsync(ListSettings query, CancellationToken ct) {
        if (OperatedSettings.RefuseTenant(services) is { } refused) return refused;

        var found = await OperatedSettings.ReadAsync(settings, catalog, null, ct).ConfigureAwait(false);
        var search = query.Search?.Trim();
        return new SettingList {
            Settings = [
                .. string.IsNullOrEmpty(search)
                    ? found
                    : found.Where(setting => setting.Key.Contains(search, StringComparison.OrdinalIgnoreCase)
                                             || setting.Description?.Contains(search, StringComparison.OrdinalIgnoreCase) == true)
            ]
        };
    }
}

/// <summary>
/// Stores a value for one setting, in force on every node once the call is committed, and answers the setting as it is now.
/// The value keeps the limits the setting declares; the call names the version it saw, so two people do not overwrite each
/// other.
/// </summary>
[Operation(SettingsModule.Set, Transports = SettingsModule.Transports)]
[Auditable(Resource = SettingsModule.Resource, RequiresTrail = false)]
[Description("Stores a new value for one setting of the application and answers the setting. The value must keep the limits its field states. Name the version settings.list answered; the call is refused when the setting was changed since.")]
[ProducesError(SettingsErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(SettingsErrors.NotEditable, ErrorKind.BusinessRule)]
[ProducesError(SettingsErrors.ApplicationWide, ErrorKind.Forbidden)]
[ProducesError(SettingsErrors.TenantRequired, ErrorKind.Forbidden)]
[ProducesError(SettingErrorCodes.InvalidValue, ErrorKind.Validation)]
[ProducesError(SettingErrorCodes.Pinned, ErrorKind.BusinessRule, typeof(SettingWriteFailure))]
[ProducesError(SettingErrorCodes.ConcurrencyConflict, ErrorKind.Conflict, typeof(SettingWriteFailure))]
internal sealed class SetSettingHandler(
    ISettingsManager settings, ISettingDefinitionCatalog catalog, IAuditScope audit, IServiceProvider services)
    : IHandler<SetSetting, Result<SettingInfo>> {
    /// <inheritdoc />
    public async ValueTask<Result<SettingInfo>> HandleAsync(SetSetting command, CancellationToken ct) {
        var found = OperatedSettings.Find(command.Key, catalog, audit, services);
        if (!found.IsSuccess) return found.Error;

        var write = await settings.SetJsonAsync(found.Value, command.Value.GetRawText(), SettingsScope.Global, command.Version, ct)
            .ConfigureAwait(false);
        return write.IsSuccess
            ? await OperatedSettings.ReadOneAsync(found.Value, settings, catalog, ct).ConfigureAwait(false)
            : OperatedSettings.AsMembersOfTheRequest(found.Value, write.Error);
    }
}

/// <summary>
/// Removes the stored value of one setting, so that the deployment's value or the declared default is in force again, and
/// answers the setting as it is now. A setting without a stored value stays as it is.
/// </summary>
[Operation(SettingsModule.Reset, Transports = SettingsModule.Transports)]
[Auditable(Resource = SettingsModule.Resource, RequiresTrail = false)]
[Description("Removes the stored value of one setting, so that the deployment's value or the declared default is in force again, and answers the setting. Name the version settings.list answered; the call is refused when the setting was changed since.")]
[ProducesError(SettingsErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(SettingsErrors.NotEditable, ErrorKind.BusinessRule)]
[ProducesError(SettingsErrors.ApplicationWide, ErrorKind.Forbidden)]
[ProducesError(SettingsErrors.TenantRequired, ErrorKind.Forbidden)]
[ProducesError(SettingErrorCodes.Pinned, ErrorKind.BusinessRule, typeof(SettingWriteFailure))]
[ProducesError(SettingErrorCodes.ConcurrencyConflict, ErrorKind.Conflict, typeof(SettingWriteFailure))]
internal sealed class ResetSettingHandler(
    ISettingsManager settings, ISettingDefinitionCatalog catalog, IAuditScope audit, IServiceProvider services)
    : IHandler<ResetSetting, Result<SettingInfo>> {
    /// <inheritdoc />
    public async ValueTask<Result<SettingInfo>> HandleAsync(ResetSetting command, CancellationToken ct) {
        var found = OperatedSettings.Find(command.Key, catalog, audit, services);
        if (!found.IsSuccess) return found.Error;

        var reset = await settings.ResetAsync(found.Value, SettingsScope.Global, command.Version, ct).ConfigureAwait(false);
        return reset.IsSuccess
            ? await OperatedSettings.ReadOneAsync(found.Value, settings, catalog, ct).ConfigureAwait(false)
            : reset.Error;
    }
}

/// <summary>What the operations share: whose settings a call works on, and which settings there are.</summary>
internal static class OperatedSettings {
    /// <summary>
    /// The refusal of a call whose scope is not the one the settings belong to (FR-028, FR-029). Settings in memory are one
    /// set for all tenants, also where the database is a store per tenant.
    /// </summary>
    public static AppError? RefuseTenant(IServiceProvider services) {
        var inTenant = services.GetService<ITenantContext>() is { IsSystemScope: false, TenantId: not null };
        var apart = services.GetService<IStoreLoop>() is not null && services.GetService<ISettingsStore>() is not InProcessSettingsStore;
        if (apart)
            return inTenant
                ? null
                : AppError.Forbidden(
                    "The settings are kept in the tenants' stores, and the call is in no tenant or in the system scope. Repeat it "
                    + "in the tenant whose settings it is about.", SettingsErrors.TenantRequired);

        return inTenant
            ? AppError.Forbidden(
                "The settings are those of the whole application, which the tenants share, and the call is in a tenant. Repeat it "
                + "in no tenant or in the system scope.", SettingsErrors.ApplicationWide)
            : null;
    }

    /// <summary>The setting a change is about; refused when there is none, or when only its module changes it.</summary>
    public static Result<SettingDefinition> Find(
        string key, ISettingDefinitionCatalog catalog, IAuditScope audit, IServiceProvider services) {
        if (RefuseTenant(services) is { } refused) return refused;
        if (!catalog.TryGet(key, out var definition) || !IsOperated(definition, catalog))
            return AppError.NotFound($"The application has no setting '{key}'.", SettingsErrors.NotFound);

        // Also for the change that is refused below: who tried to change what.
        audit.SetResourceId(definition.Key);
        return definition.IsOperatorEditable
            ? definition
            : AppError.BusinessRule(
                $"The setting '{definition.Key}' is changed by an operation of its module, and by no other.", SettingsErrors.NotEditable);
    }

    /// <summary>The settings the operations know, by module and key: all, or those under <paramref name="prefix"/>.</summary>
    public static async ValueTask<IEnumerable<SettingInfo>> ReadAsync(
        ISettingsManager settings, ISettingDefinitionCatalog catalog, string? prefix, CancellationToken ct) {
        var described = await settings.DescribeAsync(SettingsScope.Global, prefix, ct).ConfigureAwait(false);
        return described
            .Where(setting => catalog.TryGet(setting.Key, out var definition) && IsOperated(definition, catalog))
            .OrderBy(static setting => setting.Module, StringComparer.Ordinal).ThenBy(static setting => setting.Key, StringComparer.Ordinal)
            .Select(ToInfo);
    }

    /// <summary>One setting, as the list shows it.</summary>
    public static async ValueTask<Result<SettingInfo>> ReadOneAsync(
        SettingDefinition definition, ISettingsManager settings, ISettingDefinitionCatalog catalog, CancellationToken ct) {
        var found = await ReadAsync(settings, catalog, definition.Key, ct).ConfigureAwait(false);
        return found.Single(setting => setting.Key == definition.Key);
    }

    /// <summary>
    /// The refusal of a value with its messages at the member of the request they are about: <c>value</c>, and
    /// <c>value.port</c> for a member of the value.
    /// </summary>
    public static AppError AsMembersOfTheRequest(SettingDefinition definition, AppError error) {
        if (error.Data is not ValidationErrorData { FieldErrors: { } fields }) return error;

        return AppError.Validation(error.Message,
            fields.ToDictionary(field => "value" + field.Key[definition.Key.Length..], static field => field.Value), error.Code);
    }

    // A person's own settings are the application's to show, and a module that is switched off has none (FR-006, FR-021).
    private static bool IsOperated(SettingDefinition definition, ISettingDefinitionCatalog catalog) {
        return definition.AllowsScope(SettingsScope.GlobalKind) && catalog.IsModuleOn(definition);
    }

    private static SettingInfo ToInfo(SettingDescription setting) {
        return new SettingInfo {
            Key = setting.Key,
            Module = setting.Module,
            Description = setting.Description,
            Field = setting.Field,
            IsSecret = setting.IsSecret,
            Access = setting.IsPinned ? SettingAccess.Pinned
                : setting.IsOperatorEditable ? SettingAccess.Editable
                : SettingAccess.ModuleOnly,
            Source = setting.Source,
            Value = setting.ValueJson is { } json ? Parse(json) : null,
            HasValue = setting.HasValue,
            Version = setting.Version ?? 0,
            ChangedAt = setting.ChangedAt,
            ConfigurationKey = setting.ConfigurationKey,
            EnvironmentVariable = setting.EnvironmentVariable,
            IsOutOfLimits = setting.IsOutOfLimits,
            UnreadableReason = setting.IsUnreadable ? setting.UnreadableReason ?? "The value cannot be read." : null
        };
    }

    private static JsonElement? Parse(string json) {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Null ? null : document.RootElement.Clone();
    }
}
