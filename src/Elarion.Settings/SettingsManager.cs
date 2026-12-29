using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Elarion.Settings;

/// <summary>
/// Default <see cref="ISettingsManager"/> over the <see cref="ISettingResolver"/>, the
/// <see cref="ISettingsStore"/> and an <see cref="ISettingsChangeSource"/>. Registered scoped so it observes the
/// current request's <c>ICurrentUser</c>; the user is resolved lazily through <see cref="IServiceProvider"/>
/// (mirroring <c>HybridHandlerCache</c>) so global-only usage does not require an <c>ICurrentUser</c> registration.
/// </summary>
internal sealed class SettingsManager(
    ISettingDefinitionCatalog catalog,
    ISettingResolver resolver,
    ISettingPins pins,
    ISettingsStore store,
    ISettingsChangeSource changeSource,
    IElarionJsonSerialization jsonSerialization,
    IServiceProvider services,
    SettingLimits limits,
    SettingFields fields,
    ISettingValueProtector? protector = null,
    IAuditScope? audit = null) : ISettingsManager {
    private readonly SettingValueCodec _codec = new(protector);

    /// <inheritdoc />
    public async ValueTask<T> GetAsync<T>(
        SettingDefinition<T> definition,
        SettingsScope? scope = null,
        CancellationToken cancellationToken = default) {
        return (await GetResolvedAsync(definition, scope, cancellationToken).ConfigureAwait(false)).Value;
    }

    /// <inheritdoc />
    public async ValueTask<SettingValue<T>> GetResolvedAsync<T>(
        SettingDefinition<T> definition,
        SettingsScope? scope = null,
        CancellationToken cancellationToken = default) {
        var resolved = await resolver.ResolveAsync(definition, ResolveScope(scope), cancellationToken)
            .ConfigureAwait(false);
        if (resolved.ValueJson is null)
            return new SettingValue<T>(definition.Default, resolved.Source, resolved.Version, resolved.IsPinned);

        try {
            var value = JsonSerializer.Deserialize(resolved.ValueJson, jsonSerialization.GetTypeInfo<T>());
            return new SettingValue<T>(value is null ? definition.Default : value, resolved.Source, resolved.Version,
                resolved.IsPinned);
        }
        catch (JsonException ex) {
            throw new InvalidOperationException(
                $"The {resolved.Source.ToString().ToLowerInvariant()} value of setting '{definition.Key}' is not a " +
                $"valid {typeof(T).Name}.", ex);
        }
    }

    /// <inheritdoc />
    public async ValueTask<AppError?> CheckAsync<T>(
        SettingDefinition<T> definition, T value, CancellationToken cancellationToken = default) {
        catalog.Require(definition);
        return await RefuseAsync(definition, value, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<Result<SettingWrite>> SetAsync<T>(
        SettingDefinition<T> definition,
        T value,
        SettingsScope? scope = null,
        int? expectedVersion = null,
        CancellationToken cancellationToken = default) {
        var resolvedScope = ResolveScope(scope);
        if (CheckWritable(definition, resolvedScope) is { } refused) return refused;
        if (await RefuseAsync(definition, value, cancellationToken).ConfigureAwait(false) is { } invalid) return invalid;

        var json = JsonSerializer.Serialize(value, jsonSerialization.GetTypeInfo<T>());
        return await WriteAsync(definition, json, resolvedScope, expectedVersion, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<Result<SettingWrite>> SetJsonAsync(
        SettingDefinition definition,
        string json,
        SettingsScope? scope = null,
        int? expectedVersion = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(json);
        var resolvedScope = ResolveScope(scope);
        if (CheckWritable(definition, resolvedScope) is { } refused) return refused;

        var typeInfo = jsonSerialization.GetTypeInfo(definition.ValueType);
        object? value;
        try {
            value = JsonSerializer.Deserialize(json, typeInfo);
        }
        catch (JsonException exception) {
            return SettingLimits.Refusal([(definition, WhyUnreadable(json, typeInfo, exception))]);
        }

        if (value is null && !definition.IsNullable) return Refuse(definition, RequestBodyRefusal.Required);

        // As the application would have written it, so a value has one text whoever stores it.
        var canonical = JsonSerializer.Serialize(value, typeInfo);
        // An enum reads any number; only a declared member is a value.
        if (value is not null && fields.Of(definition).Choices is { } choices && !choices.Any(choice => choice.Value.GetRawText() == canonical))
            return Refuse(definition, RequestBodyRefusal.InvalidValue);
        if (await RefuseAsync(definition, value, cancellationToken).ConfigureAwait(false) is { } invalid) return invalid;

        return await WriteAsync(definition, canonical, resolvedScope, expectedVersion, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<Result<bool>> ResetAsync(
        SettingDefinition definition,
        SettingsScope? scope = null,
        int? expectedVersion = null,
        CancellationToken cancellationToken = default) {
        var resolvedScope = ResolveScope(scope);
        if (CheckWritable(definition, resolvedScope) is { } refused) return Result<bool>.Failure(refused.Error);

        if (expectedVersion is 0)
            return await store.GetAsync(resolvedScope, definition.Key, cancellationToken).ConfigureAwait(false) is null
                ? false
                : Result<bool>.Failure(ConcurrencyConflict(definition).Error);

        var before = await ReadForAuditAsync(definition, resolvedScope, cancellationToken).ConfigureAwait(false);
        var removed = await store.RemoveAsync(resolvedScope, definition.Key, expectedVersion, cancellationToken)
            .ConfigureAwait(false);
        if (!removed && expectedVersion is not null)
            return Result<bool>.Failure(ConcurrencyConflict(definition).Error);

        if (removed && before is { } old) {
            var after = await ReadForAuditAsync(definition, resolvedScope, cancellationToken).ConfigureAwait(false);
            AddChange(definition, old, after?.ValueJson, AuditChangeKind.Deleted);
        }

        return removed;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<SettingDescription>> DescribeAsync(
        SettingsScope? scope = null,
        string? keyPrefix = null,
        CancellationToken cancellationToken = default) {
        var resolvedScope = ResolveScope(scope);
        var resolved = await resolver.ResolveAllAsync(resolvedScope, keyPrefix, cancellationToken)
            .ConfigureAwait(false);

        var descriptions = new List<SettingDescription>(resolved.Count);
        foreach (var setting in resolved) {
            var definition = setting.Definition;
            var inForce = setting.IsUnreadable ? null
                : setting.Source == SettingSource.Default ? definition.SerializeDefault(jsonSerialization)
                : setting.ValueJson;
            // What the deployment wrote is checked like what is stored, so one bad value does not break who reads the list.
            object? value = null;
            string? reason = null;
            var isUnreadable = setting.IsUnreadable
                               || (inForce is not null && !definition.TryReadJson(inForce, jsonSerialization, out value, out reason));

            descriptions.Add(new SettingDescription {
                Key = definition.Key,
                Module = definition.Module,
                ValueType = definition.ValueType,
                Field = fields.Of(definition),
                IsOperatorEditable = definition.IsOperatorEditable,
                Scope = resolvedScope,
                AllowedScopes = definition.Scopes,
                IsSecret = definition.IsSecret,
                IsPinnable = definition.IsPinnable,
                IsPinned = setting.IsPinned,
                HasValue = setting.HasValue && !isUnreadable,
                Source = setting.Source,
                ValueJson = definition.IsSecret || isUnreadable ? null : inForce,
                Version = setting.Version,
                ChangedAt = setting.ChangedAt,
                ConfigurationKey = setting.Source switch {
                    SettingSource.Configuration => definition.Key,
                    SettingSource.ConfigurationFallback => definition.FallbackConfigurationKey,
                    _ => null
                },
                // Nothing checks the limits of a module that is off (SettingsStartupValidator), and nobody reads its settings.
                IsOutOfLimits = !isUnreadable && inForce is not null && SettingLimits.HasLimits(definition) && catalog.IsModuleOn(definition)
                                && await limits.FindBrokenAsync(definition, value, cancellationToken).ConfigureAwait(false) is not null,
                IsUnreadable = isUnreadable,
                UnreadableReason = setting.UnreadableReason ?? reason,
                Description = definition.Description
            });
        }

        return descriptions;
    }

    /// <inheritdoc />
    public IChangeToken Watch(SettingDefinition definition, SettingsScope? scope = null) {
        catalog.Require(definition);
        var resolvedScope = ResolveScope(scope);
        return Combine(changeSource.Watch(resolvedScope, definition.Key), resolvedScope,
            definition.ReadsDeploymentConfiguration);
    }

    /// <inheritdoc />
    public IChangeToken Watch(string? keyPrefix = null, SettingsScope? scope = null) {
        var resolvedScope = ResolveScope(scope);
        var anyPinnable = catalog.All.Any(d =>
            d.ReadsDeploymentConfiguration && SettingsPath.IsUnderPrefix(d.Key, keyPrefix));
        return Combine(changeSource.Watch(resolvedScope, keyPrefix), resolvedScope, anyPinnable);
    }

    private IChangeToken Combine(IChangeToken storeToken, SettingsScope scope, bool includeConfiguration) {
        if (!includeConfiguration || scope.Kind != SettingsScope.GlobalKind ||
            pins.GetConfigurationChangeToken() is not { } configurationToken)
            return storeToken;

        return new CompositeChangeToken([storeToken, configurationToken]);
    }

    private async ValueTask<AppError?> RefuseAsync(SettingDefinition definition, object? value, CancellationToken cancellationToken) {
        return SettingLimits.HasLimits(definition)
               && await limits.FindBrokenAsync(definition, value, cancellationToken).ConfigureAwait(false) is { } broken
            ? SettingLimits.Refusal([(definition, broken)])
            : null;
    }

    private static AppError Refuse(SettingDefinition definition, string message) {
        return SettingLimits.Refusal([(definition, new Dictionary<string, string[]> { [string.Empty] = [message] })]);
    }

    // The members the text lacks or has wrong, as for a request (ADR-0130); never a part of the text itself.
    private static IReadOnlyDictionary<string, string[]> WhyUnreadable(string json, JsonTypeInfo typeInfo, JsonException exception) {
        try {
            using var document = JsonDocument.Parse(json);
            return RequestBodyRefusal.Describe(document.RootElement, typeInfo, exception).FieldErrors!;
        }
        catch (JsonException) {
            return new Dictionary<string, string[]> { [string.Empty] = ["The value is no JSON."] };
        }
    }

    private async ValueTask<Result<SettingWrite>> WriteAsync(
        SettingDefinition definition, string json, SettingsScope scope, int? expectedVersion, CancellationToken cancellationToken) {
        var before = await ReadForAuditAsync(definition, scope, cancellationToken).ConfigureAwait(false);
        var (stored, protection) = _codec.Encode(definition, scope, json);
        var result = await store.SetAsync(scope, definition.Key, stored, protection, expectedVersion, cancellationToken)
            .ConfigureAwait(false);
        if (!result.IsSuccess) return ConcurrencyConflict(definition);

        if (before is { } old) AddChange(definition, old, json, old.IsStored ? AuditChangeKind.Modified : AuditChangeKind.Added);
        return Result<SettingWrite>.Success(new SettingWrite(result.Version));
    }

    // The value in force before a change, for the record of the audited operation that makes it; nothing is read without one.
    private async ValueTask<AuditedValue?> ReadForAuditAsync(
        SettingDefinition definition, SettingsScope scope, CancellationToken cancellationToken) {
        if (audit is not { IsActive: true }) return null;

        if (definition.IsSecret)
            return new AuditedValue(
                await store.GetAsync(scope, definition.Key, cancellationToken).ConfigureAwait(false) is { Value: not null }, null);

        try {
            var resolved = await resolver.ResolveAsync(definition, scope, cancellationToken).ConfigureAwait(false);
            return new AuditedValue(resolved.Source == SettingSource.Store,
                resolved.ValueJson ?? definition.SerializeDefault(jsonSerialization));
        }
        catch (SettingProtectionException) {
            // Stored while the setting was a secret, by a key that is gone: its text is nobody's to record.
            return new AuditedValue(true, null);
        }
    }

    // One change per setting: a secret says that it was set, replaced or removed, and every other setting from which value in
    // force to which (spec 0163, FR-024 to FR-026).
    private void AddChange(SettingDefinition definition, AuditedValue before, string? after, AuditChangeKind kind) {
        if (!definition.IsSecret && before.ValueJson == after) return;

        audit!.AddChange(new AuditChange {
            Entity = "Setting",
            Property = definition.Key,
            OldValue = before.ValueJson,
            NewValue = definition.IsSecret ? null : after,
            Kind = definition.IsSecret ? kind : AuditChangeKind.Modified
        });
    }

    private readonly record struct AuditedValue(bool IsStored, string? ValueJson);

    private Result<SettingWrite>? CheckWritable(SettingDefinition definition, SettingsScope scope) {
        catalog.Require(definition);
        if (!definition.AllowsScope(scope.Kind))
            throw new InvalidOperationException(
                $"Setting '{definition.Key}' does not allow the '{scope.Kind}' scope " +
                $"(allowed: {string.Join(", ", definition.Scopes)}).");

        if (!pins.IsPinned(definition, scope)) return null;

        return Result<SettingWrite>.Failure(AppError.Create(
            ErrorKind.BusinessRule,
            $"Setting '{definition.Key}' is pinned by deployment configuration and cannot be changed " +
            "at runtime.",
            SettingErrorCodes.Pinned,
            new SettingWriteFailure(definition.Key)));
    }

    private static Result<SettingWrite> ConcurrencyConflict(SettingDefinition definition) {
        return Result<SettingWrite>.Failure(AppError.Create(
            ErrorKind.Conflict,
            $"Setting '{definition.Key}' was changed concurrently; its version no longer matches.",
            SettingErrorCodes.ConcurrencyConflict,
            new SettingWriteFailure(definition.Key)));
    }

    private SettingsScope ResolveScope(SettingsScope? scope) {
        var resolved = scope ?? SettingsScope.Global;
        if (!resolved.IsCurrentUserPlaceholder) return resolved;

        // Resolve the ambient user lazily and fail closed when unauthenticated (for example outside HTTP).
        var currentUser = services.GetRequiredService<ICurrentUser>();
        if (!currentUser.IsAuthenticated || string.IsNullOrWhiteSpace(currentUser.UserId))
            throw new InvalidOperationException(
                "User-scoped settings require an authenticated current user with a user id.");

        return SettingsScope.User(currentUser.UserId);
    }
}
