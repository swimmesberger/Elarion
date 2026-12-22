# TimeTracking — one module in three assemblies, and a module that reads others

The module model of [ADR-0140](../../docs/decisions/0140-the-module-model.md) end to end: a module split into a
contract, an implementation and a provider part, a second module that depends on it through the contract, a third
that reports over both through their read surfaces (ADR-0171), and a host that composes them with nothing but project
references. Each module keeps its tables in a schema of its own and brings its migrations as a stream of their own
([ADR-0143](../../docs/decisions/0143-module-migration-streams.md)); each module's migrations run under a role of its
own that the database holds to the module's schema and the others' read surfaces (ADR-0172), and a host that runs as
one module is held to them while it serves (ADR-0248).

```
TimeTracking.Contract   [assembly: ModuleContracts("TimeTracking")]   ITimesheet, the request and response types
                        [assembly: ReadSurface("time_tracking.booked_hours")]
TimeTracking            [AppModule("TimeTracking", Schema = "time_tracking")]
                                                                      the timesheet store, RecordTime, Migrations/
TimeTracking.Csv        [assembly: ModulePart("TimeTracking")]        the CSV export, internal
Payroll                 [AppModule("Payroll", Schema = "payroll")]    GetPayslip, which injects ITimesheet; SetRate
                        [ReadSurface("payroll.hourly_rates")]
Statistics              [AppModule("Statistics", Schema = "statistics")]
                                                                      reports in SQL over both surfaces
TimeTracking.Api        [assembly: SwitchableModules("Payroll", "TimeTracking")]
                        UsePostgreSql(…).UseModuleRoles()
TimeTracking.Lite       the same wiring over TimeTracking and Statistics only: an application without Payroll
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
  tables, and its migrations still run. Payroll and Statistics declare schemas too and bring streams of their own.
- **Who may call.** Every operation requires its own permission (`timeTracking.record`, `payroll.payslip`, …;
  [ADR-0141](../../docs/decisions/0141-an-operation-requires-its-own-permission-by-default.md)). The host signs every
  request in as a demo administrator and grants that role everything in one line:
  `UseAuthorization(grants => grants.GrantAll("admin"))` inside `AddElarion`.

## Reading other modules: the Statistics module

Statistics is a composing module in a project of its own, the shape of a module shipped as a package. It reports over
data two other modules own, with plain SQL on the SQL session, and injects nothing of either.

- **Read surfaces.** A module publishes the relations of its schema other modules may read and join; the rest of the
  schema is private and may change without telling anyone. TimeTracking publishes the view
  `time_tracking.booked_hours` (person, project, hours), created by its `Migrations/V2__publish_booked_hours.sql` and
  declared with `[assembly: ReadSurface]` beside `[assembly: ModuleContracts]` in its contract assembly, so a reader
  that references the contract sees it. Payroll publishes `payroll.hourly_rates`, a view over its private `rates`
  table, with `[ReadSurface]` on its module class. A surface is read-only: a write goes through the owner's operations
  (`POST /rates` sets a rate).
- **Derived dependencies.** Nothing declares what Statistics reads. The build finds the schema-qualified names in the
  module's SQL text: `statistics.hoursByProject` reads `time_tracking.booked_hours`, which makes TimeTracking a
  required source; `statistics.earnings` joins it with `payroll.hourly_rates` and is marked
  `[OptionalSource("Payroll")]`, which makes Payroll an optional source. The host starts Statistics after both, runs its
  migration stream after theirs, and lists them in the composition description: Statistics `reads` TimeTracking and
  `optionalReads` Payroll. A read is never a switch: Statistics does not depend on TimeTracking the way Payroll does,
  because a switched-off module keeps its tables.
- **A required source may carry views, an optional one may not.** Statistics's own
  `Migrations/V1__create_hours_by_person.sql` creates `statistics.hours_by_person` over TimeTracking's surface, which
  `statistics.hoursByPerson` reads. A script that named Payroll's surface would not build (`ELMOD022`): it would fail on
  a database where Payroll never existed.
- **Not composed versus switched off.** Statistics references TimeTracking's contract and nothing of Payroll: the
  optional source is only SQL text, so the module builds and starts in an application that does not reference Payroll.
  There `statistics.earnings` answers the generic not-found of a closed feature, and the client shows its empty state;
  the other reports answer. The composition is fixed by the host's project references, so the sample has a second
  host for it: `TimeTracking.Lite` references TimeTracking and Statistics and nothing of Payroll. It builds, as
  TimeTracking, the required source, is composed (without it the build fails with `ELMOD024`); its database never gets
  a `payroll` schema; its composition description lists no Payroll while Statistics still names it in
  `optionalReads`; and `GET /statistics/earnings` answers 404 while `GET /statistics/hours-by-project` answers. Its
  wiring is the main host's, with an `IWorkerDirectory` of its own, because every application implements
  TimeTracking's required port. `Modules:Payroll:Enabled=false` is different: Payroll is still composed and its tables
  stay, so `statistics.earnings` keeps reading the rates Payroll kept while Payroll's own
  operations are off.
- **Wrong reads do not build.** A read of a relation another module keeps private is `ELMOD020` (or `ELMOD025` when
  only the host's build sees the owner's whole surface), a write to another module's relation `ELMOD021`, a read of a
  module the application does not compose outside an `[OptionalSource]` handler `ELMOD024`. When nothing the host
  references knows the source, as `TimeTracking.Lite` knows nothing of Payroll, such a read names a schema no module of
  the application owns, and the host's build reports `ELMOD027`: remove `[OptionalSource("Payroll")]` from
  `statistics.earnings` and `TimeTracking.Lite` no longer builds, while `TimeTracking.Api`, which composes Payroll,
  still does.
- **A schema snapshot for the readers.** The view a reader reads has no version suffix: TimeTracking changes it in a
  migration, and every reader's build must notice. The host holds the application's snapshot,
  `TimeTracking.Api/elarion-sql-schema.json`, and each module project points `ElarionSqlSchemaSnapshot` at it, as a
  packaged module points at the snapshot of the application that composes it. Statistics's statements over
  `time_tracking.booked_hours` are described there, so a change of the view breaks Statistics's build; without the
  snapshot the build warns that it cannot check them (`ELSQL045`). After a script changes, write it again from the
  scripts on a throwaway database:
  `dotnet run --project samples/TimeTracking/TimeTracking.Api -p:ElarionSqlSnapshotBuild=true -- db snapshot --output samples/TimeTracking/TimeTracking.Api/elarion-sql-schema.json`.
- **Module roles.** The host calls `UseModuleRoles()` after `UsePostgreSql`: `db migrate` gives each module
  with a schema a role of its own (`{login}_time_tracking`, `{login}_payroll`, `{login}_statistics`) that owns its
  objects and may read the other modules' surfaces and nothing else of their schemas, and runs each module's migration
  stream under its role, so a migration script of Statistics that reads `time_tracking.time_entries` is refused by the
  database (SQLSTATE 42501). The login is a member of every role and inherits it. While the host serves it sends no
  role statement: its statements run as the login, and the database refuses nothing between its modules. There the
  build is the boundary (`ELMOD020`, `ELMOD025`), and `ELMOD035` says where it cannot read a name. The login that
  migrates needs `CREATEROLE`.
- **A host that runs as a module.** `UseModuleRoles(roles => roles.RunAs = "Statistics")` starts every connection of
  the host's database with Statistics's role, so the database refuses whatever lies outside the module, whatever SQL
  text the build saw. `TimeTrackingHost.RunningAs("Statistics", …)` builds such a host over the tests' migrated
  database: it reads the earnings report over TimeTracking's and Payroll's surfaces and is refused
  `time_tracking.time_entries`. The roles exist once `db migrate` ran, so migrate before such a host serves; its own
  `db migrate` connects as the login.

## Run it

The host needs a PostgreSQL database and a login that may create roles; on start it creates the module roles and the
`time_tracking`, `payroll` and `statistics` schemas, and runs the modules' streams.

```bash
docker run -d --name time-tracking-db -e POSTGRES_PASSWORD=postgres -p 5432:5432 postgres:17-alpine
ConnectionStrings__TimeTracking='Host=localhost;Username=postgres;Password=postgres' \
  dotnet run --project samples/TimeTracking/TimeTracking.Api
curl -X POST localhost:5000/time-entries -H 'content-type: application/json' \
  -d '{"person":"ada","project":"engine","hours":3}'
curl -X POST localhost:5000/rates -H 'content-type: application/json' -d '{"person":"ada","hourlyRate":60}'
curl localhost:5000/payslips/ada
curl localhost:5000/time-entries/ada/csv
curl localhost:5000/statistics/hours-by-project
curl localhost:5000/statistics/earnings
```

`dotnet run --project samples/TimeTracking/TimeTracking.Lite` starts the host without Payroll the same way; give it a
database of its own (`docker exec time-tracking-db createdb -U postgres time_tracking_lite`, then
`Database=time_tracking_lite` in the connection string). There `statistics/earnings` answers 404.

`samples/TimeTracking/TimeTracking.Tests` runs the same requests in process against PostgreSQL in a container (the
tests that need it skip without Docker), the start check, and the module's stream with the module switched on and off.
`StatisticsTests` covers the reports, the derived order of the modules and their streams, the composition description,
the optional source switched off, and the database refusing a host that runs as Statistics a private table. `WithoutPayrollTests` starts
`TimeTracking.Lite` the same way and covers the optional source not composed.

## What the host composes

The host enables the application's command line (`RunElarionCommandAsync`), so it writes its
[composition document](../../docs/capabilities/hosting.mdx#the-composition-document) without a database
([ADR-0163](../../docs/decisions/0163-module-tooling.md)):

```bash
dotnet run --project samples/TimeTracking/TimeTracking.Api -- composition --output -
```

It lists TimeTracking with its contract assembly, its CSV part, its `time_tracking` schema, its required port
`IWorkerDirectory` implemented by the host's `StaffDirectory`, and its extension point `ITimeEntryRule` with Payroll's
`NoBlockBeyondADay` as the one contribution, and its read surface; then Payroll, which depends on TimeTracking, with its
`payroll` schema and its read surface; then Statistics, which reads TimeTracking and optionally reads Payroll; each
with its version, its switch and its permissions. `Modules__Payroll__Enabled=false` lists Payroll as off and drops its
contribution.
