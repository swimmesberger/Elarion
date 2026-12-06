# TimeTracking — one module in three assemblies

The module model of [ADR-0140](../../docs/decisions/0140-the-module-model.md) end to end: a module split into a
contract, an implementation and a provider part, a second module that depends on it through the contract, and a host
that composes them with nothing but project references.

```
TimeTracking.Contract   [assembly: ModuleContracts("TimeTracking")]   ITimesheet, the request and response types
TimeTracking            [AppModule("TimeTracking")]                   the timesheet store and RecordTime, internal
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

## Run it

```bash
dotnet run --project samples/TimeTracking/TimeTracking.Api
curl -X POST localhost:5000/time-entries -H 'content-type: application/json' \
  -d '{"person":"ada","project":"engine","hours":3}'
curl localhost:5000/payslips/ada
curl localhost:5000/time-entries/ada/csv
```

`samples/TimeTracking/TimeTracking.Tests` runs the same requests in process, and the start check.
