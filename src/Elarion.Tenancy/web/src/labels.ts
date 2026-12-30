// The module's labels, in its own namespace `tenants.*`. The application merges them into its shell's labels and may replace
// any key, for its wording or its language, without touching the module. A text with `{name}` gets the value of that name.
export const labels = {
  "tenants.nav": "Tenants",
  "tenants.title": "Tenants",
  "tenants.intro": "Each tenant has a store of its own. Suspending one keeps its data.",
  "tenants.table": "Tenants",
  "tenants.none": "The application has no tenant yet.",

  "tenants.column.id": "Id",
  "tenants.column.name": "Name",
  "tenants.column.state": "State",
  "tenants.column.createdAt": "Created",
  "tenants.column.changedAt": "State since",
  "tenants.noName": "None",

  "tenants.state.Provisioning": "Being created",
  "tenants.state.Active": "Active",
  "tenants.state.Suspended": "Suspended",
  "tenants.state.Erased": "Erased",
  "tenants.behind": "Waits for a migration",
  "tenants.behind.why": "The tenant is not served until its store is up to date.",

  "tenants.create": "New tenant",
  "tenants.create.title": "Create a tenant",
  "tenants.create.what": "It gets a store of its own and is served at once.",
  "tenants.create.id": "Id",
  "tenants.create.id.what": "Lowercase letters, digits, dashes and underscores, at most 40. It names the store, cannot be changed and is never given out again.",
  "tenants.create.name": "Name",
  "tenants.create.name.what": "For people. May be empty.",
  "tenants.create.submit": "Create",
  "tenants.created": "Created the tenant {id}",
  "tenants.finish": "Finish creating",

  "tenants.suspend": "Suspend",
  "tenants.suspend.title": "Suspend the tenant {id}?",
  "tenants.suspend.what": "Its people and devices are refused within seconds and its work stands still. Its data stays, and it can be let back in.",
  "tenants.suspended": "Suspended the tenant {id}",
  "tenants.activate": "Let back in",
  "tenants.activated": "Let the tenant {id} back in",
  "tenants.migrate": "Migrate",
  "tenants.migrated": "The store of {id} is up to date",

  "tenants.error.wholeApplicationRequired":
    "The tenants are managed by the people who run the whole application, outside every tenant.",
  "tenants.error.notFound": "The application has no such tenant any more.",
  "tenants.error.exists": "This id is taken. The id of an erased tenant is never given out again.",
  "tenants.error.invalidRequest": "The id has 1 to 40 lowercase letters, digits, dashes and underscores and starts with a letter or a digit, and a name has at most 200 characters.",
  "tenants.error.wrongState": "The tenant's state has changed since. Look at the list again.",
} as const satisfies Record<string, string>

/** A label key of the Tenants module. */
export type TenantsLabel = keyof typeof labels
