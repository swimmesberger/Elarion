---
type: Specification
title: "Spec 0163: operating settings"
description: "What an operator needs to see and change an application's settings at run time: an opt-in module with three operations over the settings the modules declare, a form derived from each declaration, limits a declaration states and every writer keeps, secrets that are never read back, an audit record per change, and a page."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T19:00:00Z }
status: stable
---
# Spec 0163: operating settings

## Intent

[Settings](../docs/concepts/settings.mdx) are the baseline: a module declares a setting with its key, type and default,
code reads the value in force, and `ISettingsManager` changes it. The page says that Elarion ships no handlers for it, so
each application writes an operation, a permission and a form for every setting an administrator should change, or
nobody can change it without a deployment. After this change a host that names the module `Settings` has operations that
list the settings its modules declare and set or reset one, and a page built on them. What the form asks for follows from
the declaration: the type, the limits, the choices and the description. The page shows where the value in force comes
from, never shows a secret, and leaves alone what the deployment has pinned.

```csharp
[SettingDefinitions]
public static partial class MailSettings {
    [Setting("mail:retries", Description = "How often a mail is tried again.", Default = 5)]
    [Range(0, 20)]
    public static partial SettingDefinition<int> Retries { get; }

    [Setting("mail:apiKey", Description = "The key of the mail provider.", Secret = true)]
    public static partial SettingDefinition<string?> ApiKey { get; }

    // Changed by the module's own operation, which checks the account first; the page shows it and does not offer it.
    [Setting("mail:sender", Description = "The address mails come from.", OperatorEditable = false)]
    public static partial SettingDefinition<string?> Sender { get; }
}
```

```csharp
[assembly: OptInModules("Settings")]

elarion.UseAuthorization(grants => grants
    .Grant("support", ElarionPermissionSets.Settings.Read)
    .Grant("administrator", ElarionPermissionSets.Settings.Operate));
```

## User scenarios

### An administrator changes a setting (P1)

- **Given** the setting `mail:retries` with the default 5 and nothing stored, **when** an administrator calls
  `settings.list`, **then** the answer holds it with its module, description, type, limits, the value 5 and the source
  "default".
- **Given** the same setting, **when** they call `settings.set` with 8, **then** the value in force is 8, the source is
  "stored", and every node reads 8 without a restart.
- **Given** a stored 8, **when** they call `settings.reset`, **then** the default 5 is in force again and the answer says
  so.
- **Given** two administrators who both opened the setting while it was 5, **when** the first stores 8 and the second
  then stores 3, **then** the second call is refused as a conflict and 8 stays.
- **Given** a host with an audit trail, **when** a setting is set or reset, **then** the trail has one record that names
  the person, the key, the value before and the value after.

### A value that cannot work is refused (P1)

- **Given** `[Range(0, 20)]` on `mail:retries`, **when** somebody sets 50 through `settings.set`, **then** the answer is a
  validation error that names the field and the limit, and nothing is stored.
- **Given** the same declaration, **when** the application's own code sets 50 through `ISettingsManager`, **then** it is
  refused in the same way.
- **Given** a setting whose value is a record with a required member, **when** the member is missing, **then** the error
  names the member.
- **Given** a value stored before the limit was declared, **when** the application reads the setting, **then** it gets
  the value as before, and `settings.list` marks it as outside its limits.

### A secret is replaced and never read (P1)

- **Given** a stored `mail:apiKey`, **when** anybody calls `settings.list`, **then** the answer says that a value is set
  and since when, and holds no part of it.
- **Given** the same secret, **when** an administrator sets a new value, **then** neither the answer nor the audit record
  nor a log line holds the old or the new value, and the record says that it was changed.
- **Given** a secret the host cannot decrypt, **when** the list is read, **then** it is marked unreadable with the reason,
  and setting a new value repairs it.

### The deployment's word stands (P1)

- **Given** a setting the deployment pins, **when** an administrator opens it, **then** they see the value in force, that
  the deployment set it, and the configuration key and environment variable that do, and no way to change it.
- **Given** the same setting, **when** `settings.set` is called for it, **then** it is refused with `settings.pinned`.
- **Given** a pinned secret, **when** it is listed, **then** the answer says that it is pinned and holds no value.

### Who may do what (P1)

- **Given** a host that references `Elarion.Settings` and does not name the module, **when** it starts, **then** it has no
  operation, permission or page for settings, and reading and changing settings in code works as before.
- **Given** a host that names it, **when** a person without a grant calls any of the operations, **then** the call is
  refused and nothing changes.
- **Given** a person who holds only `settings:read`, **when** they open the page, **then** they see the settings and no
  control that changes one, and a call of `settings.set` is refused.
- **Given** a setting declared with `OperatorEditable = false`, **when** a person who holds `settings:operate` sets it
  through `settings.set`, **then** the call is refused with `settings.not_editable`, and the module's own operation
  still changes it.

### Settings and tenants (P2)

- **Given** a database that several tenants share, **when** a caller in a tenant calls any of the operations, **then** it
  is refused with `settings.application_wide`, because the values are those of every tenant.
- **Given** the same host, **when** a caller in no tenant or in the system scope calls them, **then** they work.
- **Given** a store per tenant, **when** a caller in the tenant `north` sets a value, **then** `north` alone has it, and a
  caller in `south` sees its own.
- **Given** a store per tenant, **when** a caller in no tenant calls them, **then** the call is refused with
  `settings.tenant_required`.

### An application without settings (P2)

- **Given** a host that names the module and whose modules declare no setting, **when** the page is opened, **then** it
  says that the application's modules declare no settings and links to how one is declared.
- **Given** settings and a search text that none matches, **when** the page shows the result, **then** it says that no
  setting matches and offers to clear the search.
- **Given** settings that a person may see and none of which is stored, **when** the page is opened, **then** every one is
  shown with its default, and nothing looks like an error.

### An operator works on the page (P3)

- **Given** settings of three modules, **when** the page is opened, **then** they are grouped by module, and a search
  finds one by a part of its key or description.
- **Given** a setting, **when** it is opened, **then** the page links to its audit entries where the caller may read the
  trail.
- **Given** an application with labels for a setting in the person's language, **when** the page shows it, **then** it shows
  them in place of the key and the declared description.
- **Given** a value whose type has no form of its own, **when** it is opened, **then** it is edited as JSON and checked in
  the same way.

## Requirements

### The module

- **FR-001**: `Elarion.Settings` MUST declare the module `Settings` as opt-in, with the operations `settings.list`,
  `settings.set` and `settings.reset`.
- **FR-002**: A host that does not name the module MUST have no operation, permission or schema entry of it.
- **FR-003**: Every operation MUST require the permission of its name; the set `read` MUST hold `settings.list`, and
  `operate` all three.
- **FR-004**: The operations MUST NOT be offered to an agent of the application, and MUST be available to MCP where the
  host selects them.
- **FR-005**: A host that names the module MUST keep the settings in its SQL database without another registration
  (ADR-0306), and in memory only when it says that it has no database. One that names no database MUST be refused at start
  with a sentence that names the ways out, not naming the module among them.

### Listing

- **FR-006**: `settings.list` MUST answer every setting that allows the global scope, of every module that is on and of the
  application itself, ordered by module and key, with its key, module, description, field, source, version, time of the
  last change, and the value in force.
- **FR-007**: `settings.list` MUST take a search text and match it against key and description, ignoring case.
- **FR-008**: The source MUST be one of default, deployment fallback, stored and pinned; for a deployment's value the
  answer MUST name the configuration key and the environment variable.
- **FR-009**: The answer MUST NOT hold the value of a secret, whatever its source, and MUST say whether one is set.
- **FR-010**: A stored value that cannot be read MUST be marked with a reason that does not hold the value, and MUST NOT
  fail the list.
- **FR-011**: The answer MUST say for each setting whether the operations can change it, and if not, whether the
  deployment pins it or its module keeps it.

### The field

- **FR-012**: The field MUST state the kind of the value: text, whole number, decimal number, yes or no, one of a list of
  choices, date, time, duration, record or JSON.
- **FR-013**: The limits a declaration states with the standard validation attributes (required, length, range, pattern)
  MUST be part of the field, on the setting itself and on the members of a record value.
- **FR-014**: The field of a record value MUST describe its members one level deep; a member that is itself a record or a
  list MUST be of the kind JSON.
- **FR-015**: The field MUST be available in an application published with native AOT.

### Changing

- **FR-016**: `settings.set` MUST take the key, the new value and the version the caller saw, and MUST answer the setting
  as `settings.list` shows it.
- **FR-017**: `settings.set` and `settings.reset` MUST refuse a call whose version is not the stored one with
  `settings.concurrency_conflict`, and a call for a setting that has no stored value MUST name the version 0.
- **FR-018**: Every writer of a setting MUST be refused a value that breaks the declaration's limits, with a validation
  error per member and rule, before anything is stored.
- **FR-019**: A value in force MUST NOT be refused on reading because it breaks a limit; the list MUST mark it.
- **FR-020**: `settings.set` MUST refuse an unknown key with `settings.not_found`, a pinned setting with
  `settings.pinned`, and one declared `OperatorEditable = false` with `settings.not_editable`.
- **FR-021**: A setting whose module is switched off MUST be treated as unknown, and MUST NOT keep the others from being
  listed.
- **FR-022**: Each operation MUST change one setting. Settings that are only valid together are changed by an operation of
  their module.
- **FR-023**: A change MUST be in force on every node of a host on PostgreSQL without a restart, once it is committed.

### The record of a change

- **FR-024**: In a host with an audit trail each change MUST leave one record with the resource `settings`, the key as its
  id, and the change from the value before to the value after.
- **FR-025**: The record of a secret MUST say that it was set, replaced or removed, and MUST NOT hold a value.
- **FR-026**: A change by the application's own audited operation through `ISettingsManager` MUST put the same change on
  that operation's record.
- **FR-027**: A host without an audit trail MUST be able to use the module.

### Tenants

- **FR-028**: On a database that tenants share, all three operations MUST be refused for a caller in a tenant with
  `settings.application_wide`.
- **FR-029**: Under a store per tenant the operations MUST read and change the settings of the caller's tenant, and MUST
  be refused outside a tenant with `settings.tenant_required`.

### The page

- **FR-030**: The module MUST ship a UI package whose page lists the settings by module, searches them, and edits one at a
  time in a form built from its field.
- **FR-031**: The page MUST offer only what the caller may do, and MUST say what an empty list means.
- **FR-032**: The page MUST show a label and a description of the application for a key where it provides them, and the
  key and the declared description otherwise.
- **FR-033**: After a refused change because of a conflict, the page MUST show the value in force beside the one that was
  typed.

## Success criteria

- **SC-001**: An application with forty declared settings gets a working page by naming the module, granting two
  permission sets and mounting the page, without code per setting.
- **SC-002**: No answer, audit record, trace or log line of any scenario contains a secret's value.
- **SC-003**: A change made on one node is read on every other node of a PostgreSQL host within five seconds.
- **SC-004**: An administrator finds a setting by a word of its description and changes it in under a minute.

## Out of scope

- A person's own settings (the user scope). A preferences page belongs to the application, whose wording and grouping it
  carries.
- Several settings in one change, and a preview of what a change does.
- Changing what the deployment sets, and showing the deployment's configuration beyond the keys a setting names.
- A history of values with a way back. The audit trail has the values; setting an old one is a change like any other.
- A permission per setting. A setting that fewer people may change is `OperatorEditable = false`, and its module's
  operation has a permission of its own.
- Declaring settings at run time.

## Decisions

- [ADR-0317](../docs/decisions/0317-a-battery-s-operator-module-is-opt-in.md): the module is opt-in and follows the common
  rules.
- [ADR-0078](../docs/decisions/0078-settings-definitions-and-effective-value-resolver.md): definitions and the value in
  force.
