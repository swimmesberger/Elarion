---
type: Specification
title: "Spec 0118: tests that run the published host"
description: "A test starts the application's executable as an operator does, waits for its health, calls operations, reads its log, signs people in as a proxy would, and cuts or freezes its database connection."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T18:30:00Z }
status: stable
---
# Spec 0118: tests that run the published host

## Intent

A test host in the test's own process ([testing](../docs/capabilities/testing.mdx)) is fast and shows what handlers do.
It cannot show what only the published executable has: that the Native AOT executable works, that settings arrive through
the environment, that the server starts, waits, stops and says whether it is healthy. An application tests those by
starting the executable, and writes the same few hundred lines for it each time. The test packages an application already
references take that over.

## User scenarios

### A test runs the application as an operator does (P1)

1. **Given** the application's executable, a built or a published one, **When** a test starts it with a database's
   connection string and waits for its health, **Then** it can call its operations and read its log.
2. **Given** several tests that run at the same time, **When** each starts the executable, **Then** each server has an
   address of its own.
3. **Given** a server that ends before it is healthy, **When** the test waits, **Then** the test fails at once with the
   exit code and the log.
4. **Given** a published executable, **When** the test asks for it, **Then** the executable is copied alone into an empty
   folder and started there.
5. **Given** a command such as `health` or `db status`, **When** a test runs it, **Then** it gets the exit code and both
   outputs.

### A test signs people in as the proxy does (P1)

1. **Given** a host with [proxy identity](../docs/capabilities/proxy-identity.mdx), **When** the test starts its own
   signing proxy and gives the host the settings it offers, **Then** a request with a signed identity is let in.
2. **Given** the same, **When** the identity is expired, for another application or signed with another key, **Then** the
   host refuses it.

### A test takes the database away (P1)

1. **Given** a server whose connection string goes through the relay, **When** the test cuts the relay, **Then** open
   connections break and new ones are refused; **When** it restores it, **Then** they work again.
2. **Given** the same, **When** the test freezes the relay, **Then** connections stay open and nothing passes; **When** it
   restores it, **Then** what was sent in between arrives.

## Requirements

- **FR-001** `ElarionHostProcess.Start(options)` (`Elarion.Testing`) MUST start an executable on a free loopback port
  with the settings the test gives as configuration keys, and MUST remove an inherited setting whose value is `null`.
- **FR-002** `WaitForHealthAsync` MUST wait until `/healthz` answers with the expected status, and `WaitForLogAsync`
  until the log holds a text; both MUST fail with the log when the process ends or the time is up.
- **FR-003** `Client` MUST be an `HttpClient` for the server's address, and `Log` the output so far.
- **FR-004** `client.CallOperationAsync(name, input)` MUST call an operation on the operation wire and return the status
  and the JSON, for any `HttpClient` of an Elarion host.
- **FR-005** `RunCommandAsync(arguments)` MUST run the executable in the server's environment until it ends, and return
  the exit code, the output and the error output.
- **FR-006** With `RunAlone`, the executable MUST be started from an empty folder that is removed afterwards.
- **FR-007** Disposing MUST end the process and everything it started, also when the test failed.
- **FR-008** `TestIdentityProxy` (`Elarion.Testing`) MUST sign identities with a key of its own, publish the key, offer
  the settings that make a host trust it, and be able to sign an identity a host has to refuse.
- **FR-009** `PostgreSqlTestRelay` (`Elarion.Testing.PostgreSql`) MUST offer a connection string that leads through it, and
  `Cut`, `Freeze` and `Restore`.
- **FR-010** Nothing here MUST depend on a test framework.
- **FR-011** The runtime packages MUST NOT change for it.

## Success criteria

- **SC-001** An application that references `Elarion.Testing.PostgreSql` needs no further package and no harness code of
  its own.
- **SC-002** The same tests run against the last build and, with a path given, against the published executable.

## Out of scope

- Publishing the executable; the pipeline does that before the tests.
- Building or starting container images.
- A browser.
- Asking the process to stop gracefully; disposing ends it.
