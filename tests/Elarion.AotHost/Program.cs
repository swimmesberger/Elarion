using System.Security.Claims;
using Elarion;
using Elarion.AotHost;
using Elarion.AotHost.Members;
using Elarion.AotHost.Notes;
using Elarion.AotHost.Places;
using Elarion.AotHost.Prices;
using Elarion.AppPasswords;
using Elarion.AppPasswords.AspNetCore;
using Elarion.AspNetCore.ProxyIdentity;
using Elarion.Devices.AspNetCore;

// The modules that operate the packages are the host's choice (ADR-0317). Jobs stays out: its worker sends the reminders,
// and the script checks that nobody can look at them.
[assembly: Elarion.Abstractions.Modules.OptInModules("AppPasswords", "AuditTrail", "Devices", "DeviceUpdates", "Mail", "Settings")]

// The host the Native AOT check publishes and aot-smoke.sh calls: people sign in at a reverse proxy, which forwards a JWT;
// scripts and machines sign in with an API token over Bearer, HTTP Basic or X-Api-Key, devices with the token they paired
// with; blobs live in PostgreSQL, and so do the messages of a queue, the entries of a journal, the integration events, the mails, the
// webhooks and the key ring. Places are found by a search field and by an embedding. The script sets everything it configures (the
// ConnectionStrings, ProxyIdentity, AppPasswords, Elarion:Mail, Elarion:Webhooks, Elarion:WebhookReceivers and Elarion:KeyRing sections) through
// the environment.

// The same binary is a device of the host, so that both ends of a link run without a JIT compiler.
if (args is ["device", var address, var code, var memory]) return await SimulatedValve.RunAsync(new Uri(address), code, memory);

var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.AddElarionMigrations();

// Before AddElarion, whose default claim mapping would otherwise come first.
builder.Services.AddElarionProxyIdentity(builder.Configuration, builder.Environment);
builder.Services.AddElarionProxyIdentitySessionSection();

builder.AddElarion(elarion => elarion
    .UsePostgreSql(builder.Configuration.GetConnectionString("Default"))
    .UseAuthorization(grants => grants.GrantAll("member").GrantAll("robot")
        .Grant("device:greenhouse.valve", ElarionPermissions.Accounts.WhoAmI, ElarionPermissions.Accounts.ReportDevice, ElarionPermissions.Accounts.AskDevice)));

MembersModule.AddMembers(builder.Services);
PlacesModule.AddPlaces(builder.Services);
PricesModule.AddPrices(builder.Services);
builder.Services.AddElarionDeviceUpdates(options =>
    options.PublicKeys.Add(builder.Configuration["DeviceUpdates:PublicKey"] ?? throw new InvalidOperationException("Set DeviceUpdates:PublicKey.")));
// The default scheme is the devices'; another bearer token is an API token, and a request without one is the proxy's.
builder.Services.AddAuthentication(DeviceAuthenticationDefaults.AuthenticationScheme)
    .AddElarionDevices(static options =>
        options.ForwardWithoutCredentialTo = ApiTokenAuthenticationDefaults.AuthenticationScheme)
    .AddElarionApiTokenAuthentication(options => {
        options.ForwardWithoutCredentialTo = ProxyIdentityDefaults.AuthenticationScheme;
        options.AcceptBasic = true;
        options.TokenHeaders.Add("X-Api-Key");
        // A person's token: an application asks its user store here. Every person of this host is a member.
        options.Events.OnCreatePrincipal = static context => ValueTask.FromResult<ClaimsPrincipal?>(
            new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", context.Match.UserId), new Claim("roles", "member")], context.Scheme.Name, "sub",
                "roles")));
    });

builder.Services.AddSingleton<PrintedNotes>();
builder.Services.AddAuthorization();
builder.Services.AddElarionRateLimit("pairing", permits: 20, window: TimeSpan.FromHours(1));

builder.Services.AddElarionPostgreSqlStagedUploads();
builder.Services.AddElarionBlobUploads();

// `Elarion.AotHost health` asks the running host, `db status` its database, `key-ring check` its key ring; without a command the host serves.
if (await builder.RunElarionCommandAsync(args) is { } exitCode) return exitCode;

var app = builder.Build();

app.MapElarionHealth();

app.UseWebSockets();
app.UseAuthentication();
app.UseElarion();
app.UseAuthorization();

app.MapElarion().RequireAuthorization();
app.MapElarionClientEvents().RequireAuthorization();
app.MapElarionBlobUploads().RequireAuthorization();
app.MapElarionBlobDownloads().RequireAuthorization();
app.MapElarionDeviceProtocol("/device");
StagedUploadEndpoints.Map(app);

await app.RunAsync();
return 0;
