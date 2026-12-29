using Elarion.Abstractions.Modules;
using Elarion.Sql;

// Generation is on, and the host gets its bootstrapper, because it is an application that references Elarion
// (ADR-0152). Every module is always on, except the one that rolls out firmware: it needs the public key of the build that
// signs it, and Program.cs switches it on when there is one.
[assembly: SwitchableModules("DeviceUpdates")]

// The packages' own modules this application has: the operations on its devices and on their firmware (ADR-0317).
[assembly: OptInModules("Devices", "DeviceUpdates")]

// PostgreSQL provider trigger for the SQL mapper generator: [SqlJson] parameters bind as jsonb
// (a plain string parameter would fail PostgreSQL's type check for the meta column).
[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]
