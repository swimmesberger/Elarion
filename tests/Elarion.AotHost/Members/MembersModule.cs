using System.Security.Claims;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Modules;
using Elarion.Migrations;
using Elarion.Sql;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;

namespace Elarion.AotHost.Members;

/// <summary>ASP.NET Core Identity on the SQL session (spec 0139): accounts with a password, a role, claims and a passkey.</summary>
[AppModule("Members")]
public static partial class MembersModule {
    /// <summary>
    /// Identity from its parts, as a native host registers it: ASP.NET Core marks <c>AddIdentity</c> as unsupported when
    /// trimmed. The cookies are not the default schemes, since the host's callers sign in otherwise.
    /// </summary>
    public static void AddMembers(IServiceCollection services) {
        services.AddAuthentication().AddIdentityCookies();
        services.AddIdentityCore<Member>(static identity => identity.Lockout.MaxFailedAccessAttempts = 2)
            .AddRoles<MemberRole>()
            .AddSignInManager()
            .AddDefaultTokenProviders()
            .AddElarionPostgreSqlStores<Member, MemberRole, Guid>(static options => options.TablePrefix = "member_");
        services.AddElarionPostgreSqlIdentityPeopleDirectory(new SqlStatement($"display_name"));
        services.AddElarionPostgreSqlIdentityPrincipalDirectory<Guid>();
        services.AddCodeMigration<AddMemberDisplayName>();
        services.AddElarionIdentitySignInCheck<Member, MemberRole>();
        services.AddElarionIdentityMails();
    }
}

/// <summary>An account, with a column of the application's own.</summary>
[SqlRecord("member_users")]
public sealed partial class Member : IdentityUser<Guid> {
    [SqlKey] public override Guid Id { get; set; }

    public string? DisplayName { get; set; }
}

/// <summary>A role of an account.</summary>
[SqlRecord("member_roles")]
public sealed partial class MemberRole : IdentityRole<Guid> {
    [SqlKey] public override Guid Id { get; set; }
}

/// <summary>Adds the column of <see cref="Member.DisplayName"/>.</summary>
public sealed class AddMemberDisplayName : ICodeMigration {
    public string Version => "20260901120000";

    public string Description => "Add the display name of a member";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return context.ExecuteSqlAsync("ALTER TABLE member_users ADD COLUMN display_name text", cancellationToken);
    }
}

/// <summary>Creates an account with everything the stores keep of one, in the unit of work of the command.</summary>
[Operation("members.signUp")]
[HttpEndpoint("members")]
public sealed class SignUp(UserManager<Member> users, RoleManager<MemberRole> roles) : IHandler<SignUp.Command, Result<SignUp.Created>> {
    public sealed record Command(string Name, string Password, string DisplayName) : ICommand;

    public sealed record Created(Guid Id);

    public async ValueTask<Result<Created>> HandleAsync(Command command, CancellationToken ct) {
        var user = new Member { UserName = command.Name, DisplayName = command.DisplayName };
        var created = await users.CreateAsync(user, command.Password);
        if (!created.Succeeded) return AppError.Conflict(string.Join(", ", created.Errors.Select(static error => error.Code)));

        if (!await roles.RoleExistsAsync("editors")) {
            var role = new MemberRole { Name = "editors" };
            Check(await roles.CreateAsync(role));
            Check(await roles.AddClaimAsync(role, new Claim("permission", "pages.write")));
        }

        Check(await users.AddToRoleAsync(user, "editors"));
        Check(await users.AddClaimAsync(user, new Claim("permission", "pages.read")));
        Check(await users.ResetAuthenticatorKeyAsync(user));
        Check(await users.AddOrUpdatePasskeyAsync(user, new UserPasskeyInfo(
            user.Id.ToByteArray(), [1, 2], DateTimeOffset.UnixEpoch, 3, ["internal"], true, true, false, [4], [5])));
        var token = await users.GenerateEmailConfirmationTokenAsync(user);
        Check(await users.ConfirmEmailAsync(user, token));
        return new Created(user.Id);
    }

    private static void Check(IdentityResult result) {
        if (!result.Succeeded) throw new InvalidOperationException(result.ToString());
    }
}

/// <summary>Sends the link that resets a password with the sender of Identity, as its own endpoints do.</summary>
[Operation("members.forgotPassword")]
[HttpEndpoint("members/forgot-password")]
public sealed class ForgotPassword(UserManager<Member> users, IEmailSender sender) : IHandler<ForgotPassword.Command> {
    public sealed record Command(string Name, string Email) : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        var user = await users.FindByNameAsync(command.Name);
        if (user is null) return AppError.NotFound("No such member.");
        var code = Uri.EscapeDataString(await users.GeneratePasswordResetTokenAsync(user));
        await sender.SendEmailAsync(command.Email, "Reset your password", $"<a href=\"https://aot.test/reset?code={code}\">Reset</a>");
        return Result.Success();
    }
}

/// <summary>Signs in with a password, which issues Identity's cookie, and says who the account is.</summary>
[Operation("members.signIn")]
[HttpEndpoint("members/sign-in")]
public sealed class SignIn(
    SignInManager<Member> signIn,
    UserManager<Member> users,
    IPeopleDirectory people,
    ISqlPrincipalDirectory<Guid> principals,
    ISqlSession sql) : IHandler<SignIn.Command, Result<SignIn.Answer>> {
    public sealed record Command(string Name, string Password) : ICommand;

    public sealed record Answer(
        string Outcome, string? Name, IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions, IReadOnlyList<string> Stored,
        long PasskeySignCount);

    public async ValueTask<Result<Answer>> HandleAsync(Command command, CancellationToken ct) {
        var user = await users.FindByNameAsync(command.Name);
        if (user is null) return AppError.NotFound("No such member.");

        // A failed attempt is an answer and no failed result, which would roll the count of attempts back.
        var result = await signIn.PasswordSignInAsync(user, command.Password, isPersistent: false, lockoutOnFailure: true);
        if (!result.Succeeded) return new Answer(result.ToString(), null, [], [], [], 0);

        var principal = await signIn.CreateUserPrincipalAsync(user);
        var stored = await sql.QueryValuesAsync<string>(
            $"SELECT held.value FROM ({principals.Claims}) held WHERE held.principal_id = {user.Id} ORDER BY held.value", ct);
        return new Answer(result.ToString(), (await people.FindPersonAsync(user.Id.ToString(), ct))?.Name,
            [.. principal.FindAll(ClaimTypes.Role).Select(static claim => claim.Value)],
            [.. principal.FindAll("permission").Select(static claim => claim.Value).Order()], stored,
            (await users.GetPasskeysAsync(user)).Single().SignCount);
    }
}
