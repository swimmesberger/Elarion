// The module's labels, in its own namespace `settings.*`. The application merges them into its shell's labels and may replace
// any key, for its wording or its language, without touching the module. A text with `{name}` gets the value of that name.
// Beside them the page looks for the application's own words about a setting, here `mail:smtp`:
// - `settings.mail:smtp.label` and `.description`, in place of the key and the declared description;
// - `settings.mail:smtp.<member>.label` and `.description` for a member of a record;
// - `settings.mail:smtp.choice.<name>`, or `settings.mail:smtp.<member>.choice.<name>`, for a value to choose;
// - `settings.module.<name>` for a module.
// Without them the page shows the names and descriptions as they are declared.
export const labels = {
  "settings.nav": "Settings",
  "settings.title": "Settings",
  "settings.intro": "The values this application works with. A change is in force at once.",
  "settings.application": "Application",
  "settings.search": "Search settings",
  "settings.search.clear": "Clear search",
  "settings.count": "{count} of {total} settings",

  "settings.none": "The application's modules declare no settings.",
  "settings.none.how": "How a setting is declared",
  "settings.noMatch": "No setting matches “{search}”.",
  "settings.unknown": "The application has no setting “{key}”.",
  "settings.unknown.why": "It may belong to a module that is switched off.",
  "settings.applicationWide": "These settings are those of the whole application, and you are working for one tenant.",
  "settings.tenantRequired": "Each tenant has settings of its own. Choose the tenant whose settings you want to see.",

  "settings.back": "All settings",
  "settings.key": "Key",
  "settings.value": "Value in force",
  "settings.limits": "Allowed",
  "settings.source": "Comes from",
  "settings.source.Default": "The default of its declaration",
  "settings.source.Store": "Set here",
  "settings.source.Configuration": "The deployment, which pins it",
  "settings.source.ConfigurationFallback": "The deployment, until a value is set here",
  "settings.changedAt": "Set on",
  "settings.configurationKey": "Configuration key",
  "settings.environmentVariable": "Environment variable",
  "settings.copy.configurationKey": "the configuration key",
  "settings.copy.environmentVariable": "the environment variable",
  "settings.secret.set": "Set, not shown",
  "settings.secret.notSet": "Not set",

  "settings.badge.Default": "Default",
  "settings.badge.Store": "Set here",
  "settings.badge.Configuration": "Pinned",
  "settings.badge.ConfigurationFallback": "Deployment",
  "settings.badge.secret": "Secret",
  "settings.badge.outOfLimits": "Outside its limits",
  "settings.badge.unreadable": "Not readable",

  "settings.pinned": "The deployment pins this setting",
  "settings.pinned.why": "It has this value until the configuration key is removed from the deployment.",
  "settings.moduleOnly": "This setting is not changed here",
  "settings.moduleOnly.why": "An operation of its module changes it, which does more than store a value.",
  "settings.outOfLimits": "The value in force is outside its limits",
  "settings.outOfLimits.why": "It was set before the limits were. It stays in force; a new value has to keep them.",
  "settings.unreadable": "The value cannot be read",
  "settings.unreadable.repair": "A new value repairs it.",

  "settings.change": "Change",
  "settings.replace": "Replace",
  "settings.form": "Change the setting",
  "settings.form.value": "New value",
  "settings.form.secret": "The value in force is not shown. What you type replaces it.",
  "settings.form.save": "Save",
  "settings.saved": "Saved.",
  "settings.conflict": "Somebody changed this setting while you were typing",
  "settings.conflict.inForce": "Now in force:",
  "settings.conflict.what": "What you typed is still in the form. Saving it replaces the value above.",

  "settings.reset": "Reset",
  "settings.reset.title": "Reset this setting?",
  "settings.reset.what": "The value set here is removed. The deployment's value or the default is in force again.",
  "settings.reset.done": "Reset.",
} as const satisfies Record<string, string>

/** A label key of the Settings module. */
export type SettingsLabel = keyof typeof labels
