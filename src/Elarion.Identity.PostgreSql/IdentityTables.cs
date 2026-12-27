using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Elarion.Sql;

namespace Elarion.Identity.PostgreSql;

/// <summary>How the id columns are typed: the key types the stores take.</summary>
internal enum IdentityKeyKind {
    Guid,
    String,
    Int32,
    Int64
}

/// <summary>
/// The Identity tables of a host as its registration fixed them: their names, spliced into every statement, and the type
/// of their ids. A singleton shared by the stores, the directories and the migration step.
/// </summary>
internal sealed class IdentityTables {
    // Every column Identity's own properties map to. The stores name some of them in their statements, and the migration
    // step creates them all, so the records must map them under these names.
    private static readonly string[] UserColumns = [
        "id", "user_name", "normalized_user_name", "email", "normalized_email", "email_confirmed", "password_hash",
        "security_stamp", "concurrency_stamp", "phone_number", "phone_number_confirmed", "two_factor_enabled",
        "lockout_end", "lockout_enabled", "access_failed_count"
    ];

    private static readonly string[] RoleColumns = ["id", "name", "normalized_name", "concurrency_stamp"];

    [SuppressMessage("Elarion.Sql", "ELSQL042",
        Justification = "The schema and the prefix are checked to be plain identifiers.")]
    private IdentityTables(IdentityKeyKind key, PostgreSqlIdentityOptions options) {
        Key = key;
        Schema = Identifier(options.Schema, nameof(PostgreSqlIdentityOptions.Schema));
        Prefix = Identifier(options.TablePrefix, nameof(PostgreSqlIdentityOptions.TablePrefix)) ?? "";
        Options = options;
        Users = Table("users");
        Roles = Table("roles");
        UserClaims = Table("user_claims");
        UserLogins = Table("user_logins");
        UserTokens = Table("user_tokens");
        UserPasskeys = Table("user_passkeys");
        UserRoles = Table("user_roles");
        RoleClaims = Table("role_claims");

        SqlStatement Table(string name) {
            return SqlStatement.Verbatim(Qualified(Prefix + name));
        }
    }

    public IdentityKeyKind Key { get; }

    public Type KeyType => Key switch {
        IdentityKeyKind.Guid => typeof(Guid),
        IdentityKeyKind.Int32 => typeof(int),
        IdentityKeyKind.Int64 => typeof(long),
        _ => typeof(string)
    };

    public PostgreSqlIdentityOptions Options { get; }

    public string? Schema { get; }

    public string Prefix { get; }

    public SqlStatement Users { get; }

    public SqlStatement Roles { get; }

    public SqlStatement UserClaims { get; }

    public SqlStatement UserLogins { get; }

    public SqlStatement UserTokens { get; }

    public SqlStatement UserPasskeys { get; }

    public SqlStatement UserRoles { get; }

    public SqlStatement RoleClaims { get; }

    /// <summary>The unique index on the normalized user name, by which a taken name is told from any other violation.</summary>
    public string UserNameIndex => $"ix_{Prefix}users_normalized_user_name";

    /// <summary>The unique index on the normalized role name.</summary>
    public string RoleNameIndex => $"ix_{Prefix}roles_normalized_name";

    /// <summary>
    /// The tables of the user and role records with ids of <typeparamref name="TKey"/>, or an exception that says what the
    /// records or the options lack: a record that maps another table, or not a column the stores need, would otherwise fail
    /// at the first sign-in.
    /// </summary>
    public static IdentityTables Create<TUser, TRole, TKey>(PostgreSqlIdentityOptions options)
        where TUser : class, ISqlRecord<TUser>
        where TRole : class, ISqlRecord<TRole> {
        var key = KindOf(typeof(TKey));
        var tables = new IdentityTables(key, options);
        Check<TUser>(tables.Users, UserColumns, key, "user");
        Check<TRole>(tables.Roles, RoleColumns, key, "role");
        return tables;
    }

    /// <summary>The name with the schema before it when there is one.</summary>
    public string Qualified(string name) {
        return Schema is null ? name : Schema + "." + name;
    }

    /// <summary>
    /// The id as the database spells it as text (<c>id::text</c>), or <see langword="null"/> when <paramref name="id"/> is no
    /// key: two spellings of one id (a Guid in either case) have one canonical text.
    /// </summary>
    public string? Canonical(string? id) {
        if (id is null) return null;

        return Key switch {
            IdentityKeyKind.Guid => Guid.TryParse(id, CultureInfo.InvariantCulture, out var guid) ? guid.ToString() : null,
            IdentityKeyKind.Int32 => int.TryParse(id, CultureInfo.InvariantCulture, out var number)
                ? number.ToString(CultureInfo.InvariantCulture)
                : null,
            IdentityKeyKind.Int64 => long.TryParse(id, CultureInfo.InvariantCulture, out var number)
                ? number.ToString(CultureInfo.InvariantCulture)
                : null,
            _ => id
        };
    }

    /// <summary>Canonical ids as one array parameter of the id columns' type, so that a lookup uses the key's index.</summary>
    public SqlArray Ids(IEnumerable<string> canonical) {
        return Key switch {
            IdentityKeyKind.Guid => SqlArray.Of(canonical.Select(Guid.Parse).ToArray()),
            IdentityKeyKind.Int32 => SqlArray.Of(canonical.Select(static id => int.Parse(id, CultureInfo.InvariantCulture)).ToArray()),
            IdentityKeyKind.Int64 => SqlArray.Of(canonical.Select(static id => long.Parse(id, CultureInfo.InvariantCulture)).ToArray()),
            _ => SqlArray.Of(canonical.ToArray())
        };
    }

    private static IdentityKeyKind KindOf(Type key) {
        return key == typeof(Guid) ? IdentityKeyKind.Guid
            : key == typeof(string) ? IdentityKeyKind.String
            : key == typeof(int) ? IdentityKeyKind.Int32
            : key == typeof(long) ? IdentityKeyKind.Int64
            : throw new NotSupportedException(
                $"The Identity stores on the SQL session take Guid, string, int or long ids, not {key}.");
    }

    private static void Check<T>(SqlStatement table, string[] required, IdentityKeyKind key, string kind)
        where T : class, ISqlRecord<T> {
        var type = typeof(T).Name;
        if (T.Tenant is not null)
            throw new NotSupportedException(
                $"{type} is [SqlTenantScoped]: the Identity stores do not keep accounts per tenant as rows of one table. "
                + "Keep a store per tenant, or record which tenants an account may enter in a table of the application.");

        if (T.Table.Text != table.Text)
            throw new InvalidOperationException(
                $"{type} maps the table {T.Table.Text}, and the Identity stores keep the {kind}s in {table.Text}. Write "
                + $"[SqlRecord(\"{table.Text}\")] on {type}, or set {nameof(PostgreSqlIdentityOptions.Schema)} and "
                + $"{nameof(PostgreSqlIdentityOptions.TablePrefix)} to what the record names.");

        var columns = T.MappedColumns.ToDictionary(static column => column.Name, StringComparer.Ordinal);
        var missing = required.Where(name => !columns.ContainsKey(name)).ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException(
                $"{type} does not map {string.Join(", ", missing)}, which the Identity stores need: leave Identity's own "
                + "properties their column names, without [SqlIgnore] or [SqlColumn].");

        var generated = required.Where(name => name != "id" && columns[name].IsGenerated).ToArray();
        if (generated.Length > 0)
            throw new InvalidOperationException(
                $"{type} marks {string.Join(", ", generated)} [SqlGenerated], but Identity assigns the value.");

        var assignedByDatabase = key is IdentityKeyKind.Int32 or IdentityKeyKind.Int64;
        if (columns["id"].IsGenerated != assignedByDatabase)
            throw new InvalidOperationException(assignedByDatabase
                ? $"The database assigns the number that identifies a {kind}: declare [SqlKey, SqlGenerated] public override "
                  + $"{(key is IdentityKeyKind.Int32 ? "int" : "long")} Id {{ get; set; }} on {type}."
                : $"The store assigns the id of a {kind}, not the database: remove [SqlGenerated] from {type}.Id.");
    }

    private static string? Identifier(string? value, string option) {
        if (string.IsNullOrEmpty(value)) return null;

        if (value.All(static c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_') && !char.IsAsciiDigit(value[0]))
            return value;

        throw new ArgumentException(
            $"{nameof(PostgreSqlIdentityOptions)}.{option} is '{value}': write lower-case letters, digits and '_', starting "
            + "with a letter or '_'.");
    }
}

/// <summary>
/// The whole-row update of an application's user or role record at the concurrency stamp it was read with, composed once
/// from the columns the record maps.
/// </summary>
internal sealed class IdentityRowUpdate<T> where T : class, ISqlRecord<T> {
    public const string PreviousStamp = "elarion_previous_stamp";

    public IdentityRowUpdate() {
        var text = new StringBuilder("UPDATE ").Append(T.Table.Text).Append(" SET ");
        var first = true;
        foreach (var column in T.MappedColumns) {
            if (column.Name == "id" || column.IsKey) continue;

            // The database maintains a generated column; a numeric version counts this write as any other.
            if (column.IsGenerated) continue;

            if (!first) text.Append(", ");
            first = false;
            text.Append(column.Name).Append(" = ");
            if (column.IsVersion) text.Append(column.Name).Append(" + 1");
            else text.Append('@').Append(column.Parameter);
        }

        Text = text.Append(" WHERE id = @id AND concurrency_stamp IS NOT DISTINCT FROM @").Append(PreviousStamp).ToString();
    }

    public string Text { get; }
}
