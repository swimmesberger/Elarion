---
type: Plan
title: "Plan 0116: a health answer that asks the database, and a start that waits for it"
description: "Which packages carry the probe, the wait, the endpoint and the command, and which test covers each requirement of spec 0116."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T21:00:00Z }
status: draft
---
# Plan 0116: a health answer that asks the database, and a start that waits for it

The plan for [spec 0116](0116-health-and-a-late-database.md). The design and the rejected alternatives are in
[ADR-0272](../docs/decisions/0272-a-host-asks-its-database-before-it-starts-and-for-its-health.md).

## What changes

- `Elarion.Abstractions`: `IDatabaseProbe` and `DatabaseProbeResult`.
- `Elarion.Sql`: `SqlDatabaseProbe`, registered with the SQL session, so on every way a host names its database.
- `Elarion.Sql.PostgreSql`: on a host that runs as one module, a data source of the login for the question before the
  migrations.
- `Elarion`: `DatabaseStartWait`, which the composition inserts as the second hosted service after `ElarionStartCheck`, and
  `WaitForDatabase`. The time it leaves the probe is never zero or less, which would mean no limit to a timer.
- `Elarion.AspNetCore`: the check `elarion.database` in ASP.NET Core's health checks and the command `health`, both from
  the package's defaults, and `MapElarionHealth`.
- `tests/Elarion.AotHost` and the samples map the health with it instead of by hand.

## Tests

`DatabaseStartWaitTests` and `ElarionHealthTests` answer for the database themselves. `ElarionHostProcessTests` runs
`Elarion.AotHost` as a process against PostgreSQL, the built one or the Native AOT executable that `ELARION_AOT_HOST` names.
`aot-smoke.sh` runs the Native AOT executable in CI.

| Requirement | Tests |
|---|---|
| FR-001 | `TheHealth_FollowsTheDatabase_AndSaysNothingElse` |
| FR-002 | `TheHealth_FollowsTheDatabase_AndSaysNothingElse`, `TheProbe_AsksSqlite`, `ADatabaseThatComesLater_IsWaitedFor_AndItsLossIsTheHostsHealth` |
| FR-003 | `ADatabaseThatComesLater_IsWaitedFor_AndItsLossIsTheHostsHealth` (frozen), `ADatabaseThatHangs_IsGivenUpInTime` |
| FR-004 | `TheHealth_FollowsTheDatabase_AndSaysNothingElse`, `EveryoneMayAsk_InAHostThatRequiresSignIn` |
| FR-005 | `TheHealth_CountsTheApplicationsOwnChecks` |
| FR-006 | `OnlyAHostThatMapsIt_AnswersForItsHealth` |
| FR-007 | `TheCommand_EndsWithZero_OnlyForAHealthyServer`, `TheCommand_EndsWithOne_WhenNoServerAnswers_AndSaysWhy`, `TheCommand_WaitsFiveSecondsAtMost_ForAServerThatHangs`, `TheCommand_IsNotFooledByAnAnswerThatIsNoHealth` |
| FR-008 | `TheCommand_AsksWhereTheSettingsLetTheServerListen`, `WithoutAPortToAsk_TheCommandAsksForTheAddress` |
| FR-009 | `TheCommand_TakesAWholeAddress_InPlaceOfTheSettings` |
| FR-010 | `TheCommand_SendsAHostNameTheServerAccepts` |
| FR-011 | `OnPostgreSql_NoOtherHostedServiceStarts_BeforeTheDatabaseAnswers`, `OnlyAHostOnPostgreSql_Waits_UnlessItSaysNotTo`, `ADatabaseThatComesLater_IsWaitedFor_AndItsLossIsTheHostsHealth` |
| FR-012 | `ADatabaseThatRefuses_EndsTheStartAtOnce_WithItsOwnException`, `ADatabaseThatRefuses_EndsTheHost_AndTheTestSeesTheLog`, `AHostThatRunsAsAModule_StartsOnAnEmptyDatabase`, `AHostThatRunsAsAModule_WithAWrongPassword_EndsItsStartAtOnce`, `TheStartsQuestion_OfAHostThatRunsAsAModule_UsesTheApplicationsPasswordProvider`, `TheStartsQuestion_AsksAsTheLogin_WhenATestDatabaseReplacesAHandedDataSource` |
| FR-013 | `ADatabaseThatNeverComes_EndsTheStartAtTheLimit_WithTheLastReason`, `OnlyAHostOnPostgreSql_Waits_UnlessItSaysNotTo` |
| FR-014 | `ADatabaseThatComesLater_IsWaitedFor_AndEachReasonIsLoggedOnce`, `ADatabaseThatComesLater_IsWaitedFor_AndItsLossIsTheHostsHealth` |
| FR-015 | `ABuildTimeExport_DoesNotWait` |
| FR-016 | the Native AOT publishes in CI, and `aot-smoke.sh` |

A stop while the host waits is `AStopWhileItWaits_EndsTheWait`. SC-003 is `ADatabaseThatIsThere_IsAskedOnce`: one question
on a connection that stays in the pool for the migrations.
