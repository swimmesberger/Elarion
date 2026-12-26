---
type: Plan
title: "Plan 0118: tests that run the published host"
description: "Which test package holds the host process, the signing proxy and the database relay, and which test covers each requirement of spec 0118."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T21:00:00Z }
status: draft
---
# Plan 0118: tests that run the published host

The plan for [spec 0118](0118-tests-of-a-host-as-a-process.md).

## Where it goes

No new package. `ElarionHostProcess`, `CallOperationAsync` and `TestIdentityProxy` need the base class library only, so they
go into `Elarion.Testing`, which every test project of an application may reference whatever its database is.
`PostgreSqlTestRelay` reads a connection string with Npgsql, so it goes into `Elarion.Testing.PostgreSql`, which has it. The
proxy publishes its key over a socket of its own: a web server would bring ASP.NET Core into a package that has no
dependency today.

A package is hard to split and easy to add, so nothing here needs a decision record: taking the types into a package of
their own later costs an application one reference.

## Tests

`ElarionHostProcessTests` runs `Elarion.AotHost`, which is built with the tests but not referenced by them, or the published
executable that `ELARION_AOT_HOST` names. `PostgreSqlTestRelayTests` puts the relay in front of a server that sends back
what it gets.

| Requirement | Tests |
|---|---|
| FR-001 | `AHost_Starts_AnswersItsOperations_AndRunsItsCommands`, `ServersThatRunTogether_HaveAddressesOfTheirOwn`, `ACommand_RunsWithoutAServer_AndSettingsMayBeTakenAway`, `AnExecutableThatIsNotThere_IsNamed` |
| FR-002 | `ADatabaseThatComesLater_IsWaitedFor_AndItsLossIsTheHostsHealth`, `ADatabaseThatRefuses_EndsTheHost_AndTheTestSeesTheLog` |
| FR-003, FR-004, FR-005 | `AHost_Starts_AnswersItsOperations_AndRunsItsCommands` |
| FR-006, FR-007 | `Disposing_EndsTheServer_AndRemovesItsFolder` |
| FR-008 | `AHost_Starts_AnswersItsOperations_AndRunsItsCommands`, `AnIdentityTheHostMustNotTrust_IsRefused` |
| FR-009 | `PostgreSqlTestRelayTests`, `ADatabaseThatComesLater_IsWaitedFor_AndItsLossIsTheHostsHealth` |
| FR-010, FR-011 | the package references: `Elarion.Testing` has none but `Elarion.Abstractions` |
