using System.Text;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Stores;
using Elarion.AmbientTenant;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.ClientCommands;

/// <summary>The rules of <see cref="IClientCommands"/>.</summary>
internal sealed class ClientCommandService(
    ICommandLedger<ClientCommandLayer> ledger,
    ClientCommandCatalog catalog,
    TimeProvider time,
    IServiceProvider services) : IClientCommands {
    private IElarionJsonSerialization Json => services.GetRequiredService<IElarionJsonSerialization>();

    /// <inheritdoc />
    public async ValueTask<Result<Guid>> SendAsync(string principalId, IClientCommand command, ClientCommandOptions? options = null,
        CancellationToken cancellationToken = default) {
        ClientCommandPrincipals.Check(principalId);
        ArgumentNullException.ThrowIfNull(command);
        var declared = catalog.Get(command.GetType());
        var expires = options?.Expires ?? declared.Expires;
        ArgumentOutOfRangeException.ThrowIfLessThan(expires, ClientCommandLimits.ShortestExpiry, nameof(options));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(expires, ClientCommandLimits.LongestExpiry, nameof(options));
        var arguments = JsonSerializer.Serialize(command, Json.GetTypeInfo(declared.Type));
        if (Encoding.UTF8.GetByteCount(arguments) > ClientCommandLimits.MaxBytes)
            throw new ArgumentException(
                $"The arguments of the client command '{declared.Name}' are larger than {ClientCommandLimits.MaxBytes} bytes of "
                + "JSON.", nameof(command));

        var tenantId = TenantOf(options?.TenantId);
        await TenantLabel.SaveCallersRowsAsync(services, cancellationToken).ConfigureAwait(false);
        using var inTenant = TenantLabel.Enter(services, tenantId);
        var principal = ClientCommandPrincipals.InScope(services, principalId);
        var now = CommandTimes.Now(time);
        var entry = new LedgerCommand {
            Id = Guid.CreateVersion7(), Principal = principal, Name = declared.Name, Arguments = arguments,
            State = ClientCommandState.Waiting, RunsFor = declared.RunsFor, CreatedAt = now, ExpiresAt = now + expires
        };
        return await ledger.AddAsync(entry, declared.Replace, cancellationToken).ConfigureAwait(false)
            ? entry.Id
            : ClientCommandErrors.Full;
    }

    /// <inheritdoc />
    public async ValueTask<SentClientCommand?> FindAsync(Guid commandId, CancellationToken cancellationToken = default) {
        return (await FindEntryAsync(commandId, cancellationToken).ConfigureAwait(false))?.ToSent();
    }

    /// <inheritdoc />
    public async ValueTask<Result<TResult>> GetResultAsync<TResult>(Guid commandId,
        CancellationToken cancellationToken = default) {
        var command = await FindEntryAsync(commandId, cancellationToken).ConfigureAwait(false);
        if (command is null) return ClientCommandErrors.NotFound;
        if (command.IsOpen) return ClientCommandErrors.Open;
        if (command.State != ClientCommandState.Succeeded) return ClientCommandErrors.Unsuccessful(command.State, command.Error);

        return JsonSerializer.Deserialize(command.Result ?? "null", Json.GetTypeInfo<TResult>())
               ?? throw new JsonException($"The client answered the command '{command.Name}' without a result.");
    }

    /// <inheritdoc />
    public async ValueTask<ClientCommandPage> ListAsync(string principalId, ClientCommandQuery? query = null,
        CancellationToken cancellationToken = default) {
        ClientCommandPrincipals.Check(principalId);
        ClientCommandPrincipals.RequireStore(services);
        query ??= new ClientCommandQuery();
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.Limit, ClientCommandQuery.MaxLimit);
        var entries = await ledger
            .ListAsync(principalId, TenantLabel.Read(services), query.Before, query.Limit + 1, cancellationToken)
            .ConfigureAwait(false);
        return new ClientCommandPage {
            Items = entries.Take(query.Limit).Select(static entry => entry.ToSent()).ToArray(),
            Next = entries.Count > query.Limit ? entries[query.Limit - 1].Seq : null
        };
    }

    /// <inheritdoc />
    public async ValueTask<Result<SentClientCommand>> CancelAsync(Guid commandId, CancellationToken cancellationToken = default) {
        var command = await FindEntryAsync(commandId, cancellationToken).ConfigureAwait(false);
        if (command is null) return ClientCommandErrors.NotFound;

        await TenantLabel.SaveCallersRowsAsync(services, cancellationToken).ConfigureAwait(false);
        using var inTenant = TenantLabel.Enter(services, command.Principal.TenantId);
        var cancelled = await ledger.CancelAsync(commandId, cancellationToken).ConfigureAwait(false);
        return cancelled is null ? ClientCommandErrors.Sent : cancelled.ToSent();
    }

    private async ValueTask<LedgerCommand?> FindEntryAsync(Guid commandId, CancellationToken cancellationToken) {
        ClientCommandPrincipals.RequireStore(services);
        var command = await ledger.FindAsync(commandId, cancellationToken).ConfigureAwait(false);
        return command is not null && (TenantLabel.Read(services) is not { } tenant || tenant == command.Principal.TenantId)
            ? command
            : null;
    }

    private string? TenantOf(string? named) {
        var own = TenantLabel.Read(services);
        if (named is null || named == own) return own;
        if (own is not null)
            throw new ArgumentException($"The command names the tenant '{named}', but the caller is in the tenant '{own}'.", nameof(named));

        return services.GetService<ITenantContext>() is not null
            ? named
            : throw new ArgumentException($"The command names the tenant '{named}', but this host has no tenants.", nameof(named));
    }
}

/// <summary>Whom a caller means.</summary>
internal static class ClientCommandPrincipals {
    // The key of a principal is a hint between the nodes, which has a limit.
    private const int MaxLength = 500;

    public static void Check(string principalId) {
        ArgumentException.ThrowIfNullOrEmpty(principalId);
        if (principalId.Length > MaxLength || principalId.Contains('\0'))
            throw new ArgumentException($"A principal's id is text of at most {MaxLength} characters.", nameof(principalId));
    }

    /// <summary>The principal in the tenant of the scope.</summary>
    public static CommandPrincipal InScope(IServiceProvider services, string principalId) {
        Check(principalId);
        RequireStore(services);
        return new CommandPrincipal(principalId, TenantLabel.Read(services));
    }

    /// <summary>Under a store per tenant the application's own store has no commands.</summary>
    public static void RequireStore(IServiceProvider services) {
        if (TenantLabel.Read(services) is null && services.GetService<IStoreLoop>() is not null)
            throw new InvalidOperationException(
                "A client command is in the store of a tenant, and this scope is in none or in the system scope. Enter the tenant, or "
                + $"name it in {nameof(ClientCommandOptions)}.{nameof(ClientCommandOptions.TenantId)} when you send.");
    }
}

/// <summary>A command as the application reads it.</summary>
internal static class LedgerCommandExtensions {
    public static SentClientCommand ToSent(this LedgerCommand command) {
        return new SentClientCommand {
            Id = command.Id, PrincipalId = command.Principal.Id, TenantId = command.Principal.TenantId, Name = command.Name,
            State = command.State, Arguments = JsonElement.Parse(command.Arguments), CreatedAt = command.CreatedAt,
            ExpiresAt = command.ExpiresAt, SentAt = command.SentAt, EndedAt = command.EndedAt,
            Result = command.Result is null ? null : JsonElement.Parse(command.Result), Error = command.Error
        };
    }
}
