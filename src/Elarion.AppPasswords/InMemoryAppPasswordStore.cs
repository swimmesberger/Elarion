namespace Elarion.AppPasswords;

/// <summary>
/// An <see cref="IAppPasswordStore"/> and <see cref="IServiceAccountStore"/> in process memory: tests and single-node
/// development only, because every app password and service account is lost on restart. Register it with
/// <c>AddElarionInMemoryAppPasswordStore()</c>.
/// </summary>
public sealed class InMemoryAppPasswordStore : IAppPasswordStore, IServiceAccountStore {
    private readonly Lock _gate = new();
    private readonly List<AppPasswordRecord> _records = [];
    private readonly Dictionary<Guid, ServiceAccount> _accounts = [];

    /// <inheritdoc />
    public ValueTask<AppPasswordStoreOutcome> AddAsync(AppPasswordRecord record, int maxPerOwner,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(record);
        lock (_gate) {
            var owner = record.GetOwner();
            if (record.PrincipalKind == AppPasswordPrincipalKind.ServiceAccount) {
                if (!_accounts.TryGetValue(Guid.Parse(record.UserId), out var account))
                    return ValueTask.FromResult(AppPasswordStoreOutcome.NotFound);
                if (!account.AllowsAppPasswords) return ValueTask.FromResult(AppPasswordStoreOutcome.Refused);
            }

            RemoveExpired(owner, record.CreatedAt);
            if (_records.Count(existing => CountsWith(existing, record) && existing.ReplacedAt is null) >= maxPerOwner)
                return ValueTask.FromResult(AppPasswordStoreOutcome.LimitReached);
            Insert(record);
            return ValueTask.FromResult(AppPasswordStoreOutcome.Stored);
        }
    }

    /// <inheritdoc />
    public ValueTask<AppPasswordStoreOutcome> ReplaceAsync(Guid id, AppPasswordRecord successor,
        DateTimeOffset? validUntil, int maxReplaced, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(successor);
        lock (_gate) {
            var owner = successor.GetOwner();
            var replaced = _records.Find(record => record.Id == id && record.GetOwner() == owner);
            if (replaced is null) return ValueTask.FromResult(AppPasswordStoreOutcome.NotFound);
            if (WithAccount(replaced).ServiceAccount is { AllowsAppPasswords: false })
                return ValueTask.FromResult(AppPasswordStoreOutcome.Refused);
            if (replaced.ReplacedAt is not null) return ValueTask.FromResult(AppPasswordStoreOutcome.AlreadyReplaced);
            RemoveExpired(owner, successor.CreatedAt);
            if (validUntil is not { } until) {
                _records.RemoveAll(record => record.Id == id || record.ReplacedById == id);
            }
            else {
                if (_records.Count(record => CountsWith(record, successor) && record.ReplacedAt is not null) >= maxReplaced)
                    return ValueTask.FromResult(AppPasswordStoreOutcome.LimitReached);
                for (var i = 0; i < _records.Count; i++) {
                    if (_records[i].Id == id)
                        _records[i] = _records[i] with {
                            ReplacedAt = successor.CreatedAt,
                            ReplacedById = successor.Id,
                            ExpiresAt = _records[i].ExpiresAt < until ? _records[i].ExpiresAt : until,
                        };
                    else if (_records[i].ReplacedById == id)
                        _records[i] = _records[i] with { ReplacedById = successor.Id };
                }
            }

            Insert(successor);
            return ValueTask.FromResult(AppPasswordStoreOutcome.Stored);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AppPasswordInfo>> ListAsync(AppPasswordOwner owner,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(owner);
        lock (_gate) {
            IReadOnlyList<AppPasswordInfo> list = _records
                .Where(record => record.GetOwner() == owner)
                .OrderBy(record => record.CreatedAt)
                .ThenBy(record => record.Id)
                .Select(record => record.ToInfo())
                .ToArray();
            return ValueTask.FromResult(list);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AppPasswordInfo>> ListAllAsync(AppPasswordQuery query,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(query);
        lock (_gate) {
            IReadOnlyList<AppPasswordInfo> list = _records
                .Where(record => (query.PrincipalKind is null || record.PrincipalKind == query.PrincipalKind)
                                 && (query.Holder is null || record.Holder == query.Holder)
                                 && (query.HolderKind is null || record.Holder?.Kind == query.HolderKind)
                                 && (query.After is not { } after || record.Id.CompareTo(after) > 0))
                .OrderBy(record => record.Id)
                .Take(query.Limit)
                .Select(record => record.ToInfo())
                .ToArray();
            return ValueTask.FromResult(list);
        }
    }

    /// <inheritdoc />
    public ValueTask<AppPasswordInfo?> FindAsync(AppPasswordOwner owner, Guid id,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(owner);
        lock (_gate) {
            return ValueTask.FromResult(
                _records.Find(record => record.Id == id && record.GetOwner() == owner)?.ToInfo());
        }
    }

    /// <inheritdoc />
    public ValueTask<AppPasswordOwner?> RemoveAsync(AppPasswordOwner? owner, Guid id,
        CancellationToken cancellationToken = default) {
        lock (_gate) {
            var found = _records.Find(record => record.Id == id && (owner is null || record.GetOwner() == owner));
            if (found is not null) _records.RemoveAll(record => record.Id == id || record.ReplacedById == id);
            return ValueTask.FromResult(found?.GetOwner());
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AppPasswordOwner>> RemoveHeldAsync(AppPasswordOwner? owner, AppPasswordHolder holder,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(holder);
        lock (_gate) {
            var held = _records.FindAll(record =>
                record.Holder == holder && (owner is null || record.GetOwner() == owner));
            _records.RemoveAll(held.Contains);
            return ValueTask.FromResult<IReadOnlyList<AppPasswordOwner>>(
                held.ConvertAll(static record => record.GetOwner()));
        }
    }

    /// <inheritdoc />
    public ValueTask<AppPasswordRecord?> FindByHashAsync(string hash, CancellationToken cancellationToken = default) {
        lock (_gate) {
            var found = _records.Find(record => string.Equals(record.Hash, hash, StringComparison.Ordinal));
            return ValueTask.FromResult(found is null ? null : WithAccount(found));
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AppPasswordRecord>> FindManyAsync(IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(ids);
        lock (_gate) {
            return ValueTask.FromResult<IReadOnlyList<AppPasswordRecord>>(
                _records.FindAll(record => ids.Contains(record.Id)).ConvertAll(WithAccount));
        }
    }

    /// <inheritdoc />
    public ValueTask TouchAsync(Guid id, DateTimeOffset usedAt, DateTimeOffset staleBefore,
        CancellationToken cancellationToken = default) {
        lock (_gate) {
            var index = _records.FindIndex(record => record.Id == id);
            if (index >= 0 && (_records[index].LastUsedAt is null || _records[index].LastUsedAt < staleBefore))
                _records[index] = _records[index] with { LastUsedAt = usedAt };
            return ValueTask.CompletedTask;
        }
    }

    ValueTask<bool> IServiceAccountStore.TryAddAsync(ServiceAccount account, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(account);
        lock (_gate) {
            if (IsNameTaken(account.Name, account.Id)) return ValueTask.FromResult(false);
            _accounts.Add(account.Id, account);
            return ValueTask.FromResult(true);
        }
    }

    ValueTask<ServiceAccountUpdateOutcome> IServiceAccountStore.UpdateAsync(Guid id, ServiceAccountDetails details, long? version,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(details);
        lock (_gate) {
            if (!_accounts.TryGetValue(id, out var account))
                return ValueTask.FromResult(ServiceAccountUpdateOutcome.NotFound);
            if (version is { } expected && expected != account.Version)
                return ValueTask.FromResult(ServiceAccountUpdateOutcome.Changed);
            if (IsNameTaken(details.Name, id)) return ValueTask.FromResult(ServiceAccountUpdateOutcome.NameTaken);
            _accounts[id] = account with {
                Name = details.Name, Description = details.Description, Roles = details.Roles,
                Permissions = details.Permissions, AllowsAppPasswords = details.AllowsAppPasswords,
                Version = account.Version + 1,
            };
            return ValueTask.FromResult(ServiceAccountUpdateOutcome.Updated);
        }
    }

    ValueTask<bool> IServiceAccountStore.SetDisabledAsync(Guid id, DateTimeOffset? disabledAt,
        CancellationToken cancellationToken) {
        lock (_gate) {
            if (!_accounts.TryGetValue(id, out var account)) return ValueTask.FromResult(false);
            if (disabledAt is null != account.DisabledAt is null)
                _accounts[id] = account with { DisabledAt = disabledAt, Version = account.Version + 1 };
            return ValueTask.FromResult(true);
        }
    }

    ValueTask<ServiceAccount?> IServiceAccountStore.FindAsync(Guid id, CancellationToken cancellationToken) {
        lock (_gate) {
            return ValueTask.FromResult(_accounts.GetValueOrDefault(id));
        }
    }

    ValueTask<IReadOnlyList<ServiceAccount>> IServiceAccountStore.ListAsync(CancellationToken cancellationToken) {
        lock (_gate) {
            IReadOnlyList<ServiceAccount> list = _accounts.Values
                .OrderBy(static account => account.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return ValueTask.FromResult(list);
        }
    }

    ValueTask<bool> IServiceAccountStore.DeleteAsync(Guid id, CancellationToken cancellationToken) {
        lock (_gate) {
            if (!_accounts.Remove(id)) return ValueTask.FromResult(false);
            var owner = AppPasswordOwner.ServiceAccount(id);
            _records.RemoveAll(record => record.GetOwner() == owner);
            return ValueTask.FromResult(true);
        }
    }

    private AppPasswordRecord WithAccount(AppPasswordRecord record) {
        return record.PrincipalKind == AppPasswordPrincipalKind.ServiceAccount
            ? record with { ServiceAccount = _accounts.GetValueOrDefault(Guid.Parse(record.UserId)) }
            : record;
    }

    private bool IsNameTaken(string name, Guid id) {
        return _accounts.Values.Any(account =>
            account.Id != id && string.Equals(account.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    // App passwords with a holder and those without one have a cap each (ADR-0266).
    private static bool CountsWith(AppPasswordRecord existing, AppPasswordRecord added) {
        return existing.GetOwner() == added.GetOwner() && existing.Holder is null == added.Holder is null;
    }

    private void RemoveExpired(AppPasswordOwner owner, DateTimeOffset now) {
        _records.RemoveAll(record => record.GetOwner() == owner && record.ExpiresAt <= now);
    }

    private void Insert(AppPasswordRecord record) {
        if (_records.Exists(existing => string.Equals(existing.Hash, record.Hash, StringComparison.Ordinal)))
            throw new InvalidOperationException("An app password with this hash already exists.");
        _records.Add(record);
    }
}
