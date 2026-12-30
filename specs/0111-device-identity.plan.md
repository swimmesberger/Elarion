---
type: Plan
title: "Plan 0111: device identity"
description: "How spec 0111 is built: the device table and its migration, IDevices on the catalog session, pairing as one statement sequence that can be repeated, the ASP.NET Core scheme, ending connections across nodes, the test for each requirement, and the pages that change with the code."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-25T15:00:00Z }
status: draft
---
# Plan 0111: device identity

The plan for [spec 0111](0111-device-identity.md). The decisions and the rejected alternatives are in
[ADR-0269](../docs/decisions/0269-a-device-is-a-row-paired-in-the-callers-unit-of-work.md). FR-030 to FR-032 need the close
of [spec 0110](0110-controlled-connections.md), pull request 1; everything else can be built before it.

## Packages

- `Elarion.Devices`: the contract and what both sides need: `IDevices`, `Device`, `DeviceState`, the request and option
  records, `DevicePrincipal`, `HmacChallengeVerifier`, the token's form, the in-memory store. Still without a database.
- `Elarion.Devices.PostgreSql`: the store, its migrations, the listener that ends connections.
- `Elarion.Devices.AspNetCore`, new: the scheme and `DeviceRateLimit`. References `Elarion.Devices` and ASP.NET Core.

Taking the PostgreSQL package into `Elarion.Devices`, as [Devices](../docs/devices.md) section 9 plans, waits for slice 4,
which brings the client package a .NET device then references instead.

`IDevicePairingService`, `IDeviceKeyStore`, `IPairingCodeStore` and their in-memory stores go. `HmacChallengeVerifier` asks
one small contract, `IDeviceCredentials`, which also answers a token: both stores implement it beside `IDevices`, and so does
a store of an application's own.

## Tables

Version 3 of the stream `Elarion.Devices`, in the catalog:

```sql
CREATE TABLE elarion_devices (
    device_id        varchar(128) PRIMARY KEY,
    tenant_id        text,
    kind             varchar(64)  NOT NULL,
    name             varchar(200) NOT NULL,
    state            smallint     NOT NULL,
    hardware_id      varchar(128),
    token_hash       varchar(64),
    next_token_hash  varchar(64),
    kind_assigned    boolean      NOT NULL,          -- false: adopted from an earlier version, kind still 'device'
    credential_generation integer NOT NULL,          -- raised by every pairing: ends the connections made before it
    refused_at       timestamptz,
    refused_for      varchar(128),                   -- the device the chip belongs to
    created_at       timestamptz  NOT NULL,
    paired_at        timestamptz
);
CREATE UNIQUE INDEX "UX_elarion_devices_hardware_id"
    ON elarion_devices (COALESCE(tenant_id, ''), hardware_id) WHERE hardware_id IS NOT NULL AND state <> 3;
CREATE INDEX "IX_elarion_devices_tenant_id_device_id" ON elarion_devices (tenant_id, device_id);

ALTER TABLE elarion_device_pairing_codes
    ADD COLUMN adopt boolean NOT NULL DEFAULT false,
    ADD COLUMN used_token_hash varchar(64),
    ADD COLUMN paired_device_id varchar(128),
    ADD COLUMN repeat_until timestamptz;             -- set when the code is used
CREATE INDEX "IX_elarion_device_pairing_codes_paired_device_id"
    ON elarion_device_pairing_codes (paired_device_id) WHERE paired_device_id IS NOT NULL;
```

The step then inserts the devices of FR-035 from both existing tables. `elarion_device_keys` stays as it is.

**Rolling deployment (FR-036).** An older node writes only `elarion_device_keys`, and its redeem deletes the code's row. A key
without a device row is therefore adopted when it is first verified or paired, with the insert of the migration. A used code
keeps its row, so that it can be repeated, and an older node would redeem it a second time: it looks at `expires_on_utc`
alone. Using a code therefore sets `expires_on_utc` to now, and `repeat_until` to when the code would have expired.

## The store

- `IDevices` is scoped and writes on `ISqlOwnStoreSession`, which on one database is the request's session and its unit of
  work. Under a store per tenant that session commits per statement, so the calls with several statements open a
  transaction on `ISqlOwnStoreDatabase`; one private method makes that choice.
- **`PairAsync`**, in one transaction:
  1. Read the code without a lock: it names the device, and every operation locks in one order, hardware id, devices by
     their ids, code, so that none waits for another in a circle.
  2. With a hardware id, take a transaction-scoped advisory lock on the tenant and that id, in a new framework scope of
     `AdvisoryLockKey`, and look for the device that holds it. Two pairings with one hardware id so run one after the other,
     and the unique index stays a safeguard nobody should meet.
  3. Known elsewhere and not to be adopted: end the transaction, write the refusal, return the error.
  4. Lock the devices concerned in the order of their ids, then the code with `FOR UPDATE`. That lock is what makes one of two
     callers win. Used, with the same token hash and before `repeat_until`: answer from the row and the device. Otherwise
     check state and kind, write the device, the credential and the code.
- **The refusal of FR-018** is written on a session of its own, because the caller's transaction is about to be rolled back.
  This transaction has not locked the device's row at that point, so the write does not wait for it. A handler that locked
  the row itself would block it, so the write has a lock timeout of one second; when that passes, the refusal is logged and
  the pairing still answers.
- **Verifying** is one `SELECT` by primary key on a session of its own, without a cache (FR-025). When the token matches
  `next_token_hash`, one `UPDATE … WHERE next_token_hash = …` makes it the current one.
- Device id and hash are compared as text in constant time after the row was read.
- The tenant label is `TenantLabel` of `src/Shared/AmbientTenant`, as for jobs.
- Codes that are neither valid nor repeatable any more are deleted by `IssueCodeAsync`, at most 100 per call.

## The scheme

`DeviceAuthenticationHandler`, written on `AuthenticationHandler<T>` without reflection, on the model of
`AppPasswordSchemeHandler`. The form is exactly one dot, with the id's alphabet before it and base64url after it; a JWT has
two dots and an app password none, so both pass by. The principal's claim types come from `ClaimsCurrentUserOptions` and
the tenant's from `TenantScopingOptions`, as the host configured them. An event `OnCreatePrincipal` lets the application add
claims.

## Ending connections

- After the commit the store sends the device id over `ISqlHints` on the channel `elarion_devices`; the sender's node hears
  it too. In the caller's unit of work a participant of the session (`DeviceChangeNotice`, on the model of `JobsCommitted`)
  sends it, so a transaction somebody else began works as well. The notice names every device whose row was written, a
  rename too: which change it was is read from the row, and a needless notice costs one read, only on a node that has the
  device connected.
- `DeviceConnectionGuard`, a hosted service in `Elarion.Devices.PostgreSql`: on a notice it reads the device's state and
  `credential_generation` and ends the connections whose principal is that device. When it begins to listen again, and every
  50 seconds, it reads all devices connected to this node in one statement. The spec allows 60 seconds, the read and the
  close included.
- Pairing again must end a connection although the device is `Active`. The principal carries the generation it signed in
  with as a claim; a replaced token does not raise it, so its connections stay.
- It is an `IClientConnectionObserver` as well and checks a device once more when it connects or is promoted (FR-031). The
  registry calls it after it added the connection, so a change is either in the row it reads or its notice finds the
  connection. It asks for the registry when it needs it, not in its constructor, because the registry asks for its
  observers in its own.
- Without `Elarion.Connections` in the host there is no registry, and the service does nothing.

## Tests

In `tests/Elarion.Tests/Devices`, on the PostgreSQL container, with and without EF Core. The rules of FR-001 to FR-024 run as
one contract suite against both stores, except where a unit of work is needed.

| Requirement | Test |
| --- | --- |
| FR-001 to FR-005 | the contract suite; every pair of states and operations |
| FR-006 | roll back after each call: nothing is left; commit: all of it, with a row of the test's own |
| FR-007, FR-028 | two tenants, rows per tenant and store per tenant; an operation a device calls runs in its tenant |
| FR-008 | a second code makes the first one unknown; a `Blocked` and a `Retired` device get none |
| FR-009 to FR-011, SC-004 | the connection cut after each statement and after the commit, then the same request again |
| FR-012 | 50 callers with one code |
| FR-013 | 42, 43, 128 and 129 characters, other alphabets, none |
| FR-014 | pairing again with a token and with a key, each over each: the earlier credential is refused |
| FR-015 | 250 expired codes and three new ones: the expired are gone, a code that can still be repeated is not |
| FR-016 to FR-019 | the two scenarios; two chips with one hardware id at once; a blocked device; another kind; another tenant |
| FR-020, SC-002 | no table, log line, span or exception holds the token after pairing, signing in and failing |
| FR-021 to FR-023 | beside the API token and a JWT scheme; the answers of every refusal, compared byte by byte |
| FR-024 | the overlap, a second replacement before the first was used, two requests with the new token at once |
| FR-025, FR-030, FR-031 | two hosts on one database: block, then a request and an open connection on the other; a hint suppressed; a block between authentication and registration |
| FR-026, FR-027, FR-029 | the principal of a token and of a key; the partition keys |
| FR-032 | a person whose user id equals a device id |
| FR-033, FR-034 | the existing HMAC tests; the start with and without the setting, protector and stored keys |
| FR-035 to FR-037 | tables filled by versions 1 and 2, migrated, one id with a dot in it; the older version's statements as literal SQL afterwards, also on a code that was used |
| FR-038, SC-005 | an import, repeated, and a sign-in with the old token |
| FR-039 | a handler that fails after `PairAsync` under a store per tenant, then the repeat |
| FR-040 | the contract suite |

`Elarion.AotHost` signs a device in, so the scheme is checked under Native AOT. A benchmark measures a signed-in request
against an anonymous one; one statement by primary key is what it should cost.

## Order

1. Table, migration, `IDevices`, pairing, import, in-memory store; the old services go (FR-001 to FR-019, FR-033 to FR-040).
2. The token, the scheme, the caller, the partition key (FR-020 to FR-029).
3. Ending connections, after pull request 1 of plan 0110 (FR-030 to FR-032).

## Pages that change with the code

- `capabilities/devices.mdx`, rewritten around the device; `connections/device-gateway.mdx` and `websocket.mdx` (a device
  signed in by its token before the socket is accepted); `tenant-stores.mdx`; `reference/packages.mdx` and
  `reference/configuration.mdx`; the `elarion` skill's section on devices.
- `CHANGELOG.md`, as breaking: the three services and what to call instead, `AllowDeviceKeys`, the roles a device now has.

## Validation

`make check`, the baseline of `CONTRIBUTING.md`, the AOT smoke test, the website's build and link check.
