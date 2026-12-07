# TimeTracking — one module in three assemblies

The module model of [ADR-0140](../../docs/decisions/0140-the-module-model.md) end to end: a module split into a
contract, an implementation and a provider part, a second module that depends on it through the contract, and a host
that composes them with nothing but project references. The module keeps its tables in a schema of its own and brings
its migrations as a stream of their own ([ADR-0143](../../docs/decisions/0143-module-migration-streams.md)).

```
TimeTracking.Contract   [assembly: ModuleContracts("TimeTracking")]   ITimesheet, the request and response types
TimeTracking            [AppModule("TimeTracking", Schema = "time_tracking")]
                                                                      the timesheet store, RecordTime, Migrations/
TimeTracking.Csv        [assembly: ModulePart("TimeTracking")]        the CSV export, internal
Payroll                 [AppModule("Payroll")]                        GetPayslip, which injects ITimesheet
TimeTracking.Api        [assembly: SwitchableModules("Payroll", "TimeTracking")]
```

- **Membership.** Everything in `TimeTracking.Csv` belongs to TimeTracking although its namespace is its own: its
  `[Service]` and its handler register through the generated `TimeTrackingModulePartElarionModuleServices`, which
  the host calls inside the module's switch.
- **Derived dependency.** Payroll injects `ITimesheet`, a type of TimeTracking's contract assembly, so Payroll depends
  on TimeTracking. Nothing declares it; the host starts TimeTracking first.
- **Switches.** The host names both modules switchable. `Modules:Payroll:Enabled=false` switches Payroll off;
  `Modules:TimeTracking:Enabled=false` alone refuses to start, naming Payroll and TimeTracking, because Payroll would
  inject a contract nobody registered. A module the host does not name is always on.
- **One export.** In `TimeTracking` and `TimeTracking.Csv` only the module class is public; a public type there is
  reported (`ELMOD011`). Payroll is a module in one assembly and keeps the single-project rules.
- **A migration stream.** TimeTracking declares its schema, so its `Migrations/V1__create_time_entries.sql` is version 1
  of the module's own stream, recorded in `time_tracking.elarion_schema_history`, apart from the application's
  `elarion_schema_history`. The host calls `AddElarionMigrations()` without naming a script: the generated
  `AddElarion` registers the module's stream. It does so outside the module's switch: a switched-off module keeps its
  tables, and its migrations still run.
- **Who may call.** Every handler requires its operation's permission (`timeTracking.record`, `payroll.payslip`, …;
  [ADR-0141](../../docs/decisions/0141-an-operation-requires-its-own-permission-by-default.md)). The host signs every
  request in as a demo administrator and grants that role everything in one line:
  `UseAuthorization(grants => grants.GrantAll("admin"))` inside `AddElarion`.

## Run it

The host needs a PostgreSQL database; on start it creates the `time_tracking` schema and runs the module's stream.

```bash
docker run -d --name time-tracking-db -e POSTGRES_PASSWORD=postgres -p 5432:5432 postgres:17-alpine
ConnectionStrings__TimeTracking='Host=localhost;Username=postgres;Password=postgres' \
  dotnet run --project samples/TimeTracking/TimeTracking.Api
curl -X POST localhost:5000/time-entries -H 'content-type: application/json' \
  -d '{"person":"ada","project":"engine","hours":3}'
curl localhost:5000/payslips/ada
curl localhost:5000/time-entries/ada/csv
```

`samples/TimeTracking/TimeTracking.Tests` runs the same requests in process against PostgreSQL in a container (the
tests that need it skip without Docker), the start check, and the module's stream with the module switched on and off.

## What the host composes

The host enables the application's command line (`RunElarionCommandAsync`), so it writes its
[composition document](../../docs/capabilities/hosting.mdx#the-composition-document) without a database
([ADR-0163](../../docs/decisions/0163-module-tooling.md)):

```bash
dotnet run --project samples/TimeTracking/TimeTracking.Api -- composition --output -
```

It lists TimeTracking with its contract assembly, its CSV part, its `time_tracking` schema, its required port
`IWorkerDirectory` implemented by the host's `StaffDirectory`, and its extension point `ITimeEntryRule` with Payroll's
`NoBlockBeyondADay` as the one contribution; then Payroll, which depends on TimeTracking; each with its version, its
switch and its permissions. `Modules__Payroll__Enabled=false` lists Payroll as off and drops its contribution.
