// Labels and formatting. Every text Elarion's components show is a key under the namespace `elarion`, with an
// English default here; an application supplies its other locales and may override any key (ADR-0112, section 5).
// Modules use the same service for their own namespaces.
import type {ErrorKind} from "./errors.js"

/** Parameters interpolated into a label: `{name}` in the text is replaced by `params.name`. */
export type LabelParams = Readonly<Record<string, string | number>>

/** The labels and formatting service of the shell contract. */
export interface Labels {
  /** The BCP 47 locale every formatter uses. */
  readonly locale: string
  /** The IANA time zone dates are shown in; undefined uses the browser's. */
  readonly timeZone: string | undefined
  /** The text of `key`, with `{name}` placeholders filled from `params`; the key itself when nothing defines it. */
  t(key: string, params?: LabelParams): string
  /** Whether a text is defined for `key`. */
  has(key: string): boolean
  formatNumber(value: number, options?: Intl.NumberFormatOptions): string
  /** A date (`2026-12-06`, a timestamp or a Date) as a calendar date. */
  formatDate(value: string | number | Date, options?: Intl.DateTimeFormatOptions): string
  /** A timestamp as date and time. */
  formatDateTime(value: string | number | Date, options?: Intl.DateTimeFormatOptions): string
  /**
   * How long before or after `now` a time is, in its largest whole unit: "5 minutes ago", "in 3 days"; "now" within a
   * minute. `now` is the current time when omitted; `useNow` of `/react` keeps it current on a page.
   */
  formatRelativeTime(value: string | number | Date, now?: number): string
  /** An amount of money; `minorUnits` divides an integer amount in cents (2 by default for `fromMinorUnits`). */
  formatMoney(amount: number, currency: string, options?: { readonly fromMinorUnits?: boolean; readonly minorUnits?: number }): string
}

/** Elarion's English texts, by key. */
export const defaultLabels: Readonly<Record<string, string>> = {
  "elarion.action.cancel": "Cancel",
  "elarion.action.close": "Close",
  "elarion.action.confirm": "Confirm",
  "elarion.action.dismiss": "Dismiss",
  "elarion.action.refresh": "Refresh",
  "elarion.action.retry": "Try again",
  "elarion.action.submit": "Save",
  "elarion.action.submitting": "Saving…",
  "elarion.action.commit": "Apply",
  "elarion.action.actions": "Actions",
  "elarion.confirm.title": "Are you sure?",
  "elarion.confirm.destructive": "This cannot be undone.",
  "elarion.confirm.type": "Type {text} to confirm",
  "elarion.confirm.pending": "Working…",
  "elarion.copy.action": "Copy {what}",
  "elarion.copy.copied": "Copied",
  "elarion.copy.failed": "Copying failed. Select the text and copy it by hand.",
  "elarion.decision.title": "A decision is needed",
  "elarion.preview.title": "Check before applying",
  "elarion.preview.changed": "The outcome changed since you checked it. Review it again before applying.",
  "elarion.form.required": "Required",
  "elarion.form.invalid": "Check the highlighted fields.",
  "elarion.list.empty": "Nothing here yet.",
  "elarion.list.loading": "Loading…",
  "elarion.list.select-row": "Select row",
  "elarion.list.select-all": "Select all rows",
  "elarion.list.selected": "{count} selected",
  "elarion.list.select-hint": "Select rows to act on several at once.",
  "elarion.list.selection": "Selected rows",
  "elarion.list.clear-selection": "Clear selection",
  "elarion.list.sort-ascending": "Sorted ascending",
  "elarion.list.sort-descending": "Sorted descending",
  "elarion.list.sort-by": "Sort by {column}",
  "elarion.list.presets": "Views",
  "elarion.list.preset-all": "All",
  "elarion.nav.operations": "Operations",
  "elarion.related.label": "Related",
  "elarion.pager.label": "Pagination",
  "elarion.pager.previous": "Previous page",
  "elarion.pager.next": "Next page",
  "elarion.pager.page": "Page {page}",
  "elarion.pager.page-of": "Page {page} of {pages}",
  "elarion.pager.total": "{total} total",
  "elarion.pager.size": "Rows per page",
  "elarion.combobox.search": "Search…",
  "elarion.combobox.empty": "No matches.",
  "elarion.combobox.more": "More match. Keep typing to narrow them.",
  "elarion.combobox.similar": "Nothing found for “{search}”. Similar:",
  "elarion.combobox.clear": "Clear",
  "elarion.combobox.placeholder": "Choose…",
  "elarion.date.pick": "Pick a date",
  "elarion.date.invalid": "Enter a date like {example}.",
  "elarion.date.before-min": "Pick {min} or later.",
  "elarion.date.after-max": "Pick {max} or earlier.",
  "elarion.calendar.previous-month": "Previous month",
  "elarion.calendar.next-month": "Next month",
  "elarion.duration.invalid": "Enter a duration like 1:30 or 1.5 h.",
  "elarion.duration.below-min": "Enter at least {min}.",
  "elarion.duration.above-max": "Enter at most {max}.",
  "elarion.value.unset": "Not set",
  "elarion.value.empty": "Empty",
  "elarion.value.yes": "Yes",
  "elarion.value.no": "No",
  "elarion.value.between": "{min} to {max}.",
  "elarion.value.min": "{min} or more.",
  "elarion.value.above": "More than {min}.",
  "elarion.value.max": "{max} or less.",
  "elarion.value.below": "Less than {max}.",
  "elarion.value.decimals": "Up to {places} decimal places.",
  "elarion.value.min-length": "At least {min} characters.",
  "elarion.value.max-length": "Up to {max} characters.",
  "elarion.value.duration": "Such as 30s, 1h 30m, 2d or 01:30:00.",
  "elarion.value.duration.invalid": "Enter a duration like 30s, 1h 30m or 01:30:00.",
  "elarion.value.json": "Written as JSON.",
  "elarion.value.json.invalid": "This is not valid JSON.",
  "elarion.refusal.unauthenticated": "Sign in to do this.",
  "elarion.refusal.permission": "You lack the permission {name}.",
  "elarion.refusal.role": "You lack the role {name}.",
  "elarion.secret.show": "Show the value",
  "elarion.toast.region": "Notifications ({hotkey})",
  "elarion.toast.label": "Notification",
  "elarion.validation.required": "Fill this in.",
  "elarion.validation.too-short": "Use at least {min} characters.",
  "elarion.validation.too-long": "Use at most {max} characters.",
  "elarion.validation.too-small": "Enter {min} or more.",
  "elarion.validation.too-large": "Enter {max} or less.",
  "elarion.validation.not-above": "Enter more than {min}.",
  "elarion.validation.not-below": "Enter less than {max}.",
  "elarion.validation.too-few": "Choose at least {min}.",
  "elarion.validation.too-many": "Choose at most {max}.",
  "elarion.validation.whole-number": "Enter a whole number.",
  "elarion.validation.step": "Enter a multiple of {step}.",
  "elarion.validation.email": "Enter an e-mail address like name@example.com.",
  "elarion.validation.url": "Enter a web address like https://example.com.",
  "elarion.validation.format": "This does not have the expected format.",
  "elarion.validation.choice": "Choose one of the options.",
  "elarion.validation.file-size": "The file is larger than {max}.",
  "elarion.validation.file-type": "Files of this type are not accepted. Accepted: {types}.",
  "elarion.validation.invalid": "This value is not valid.",
  "elarion.error.validation.title": "Some values are not valid",
  "elarion.error.not_found.title": "Not found",
  "elarion.error.not_found.description": "It may have been removed, or the link is wrong.",
  "elarion.error.conflict.title": "Something changed in the meantime",
  "elarion.error.conflict.description": "Reload and try again.",
  "elarion.error.forbidden.title": "Not allowed",
  "elarion.error.forbidden.description": "You do not have the permission for this.",
  "elarion.error.unauthorized.title": "Signed out",
  "elarion.error.unauthorized.description": "Sign in again to continue.",
  "elarion.error.business_rule.title": "Not possible",
  "elarion.error.decision_required.title": "A decision is needed",
  "elarion.error.rate_limited.title": "Too many attempts",
  "elarion.error.rate_limited.description": "Wait a moment, then try again.",
  "elarion.error.internal.title": "Something went wrong",
  "elarion.error.internal.description": "Try again. If it keeps failing, quote the reference below.",
  "elarion.error.internal.reference": "Reference: {reference}",
  "elarion.error.internal.reference.what": "the reference",
  "elarion.error.unavailable.title": "Back soon",
  "elarion.error.unavailable.description": "The service is not available right now. Try again in a moment.",
  "elarion.error.timeout.title": "This is taking too long",
  "elarion.error.timeout.description": "Try again.",
  "elarion.error.network.title": "No connection",
  "elarion.error.network.description": "Check the connection and try again.",
  "elarion.error.cancelled.title": "Cancelled",
}

/** The label key of an error kind's title and description. */
export function errorLabelKeys(kind: ErrorKind): { readonly title: string; readonly description: string } {
  return {title: `elarion.error.${kind}.title`, description: `elarion.error.${kind}.description`}
}

/** Options of {@link createLabels}. */
export interface LabelOptions {
  readonly locale?: string
  readonly timeZone?: string
  /** The application's texts by key: its own namespaces and any override of Elarion's. */
  readonly messages?: Readonly<Record<string, string>>
  /** Texts used when `messages` has none; Elarion's English defaults when omitted. */
  readonly fallback?: Readonly<Record<string, string>>
}

/** A labels service over the application's texts and Elarion's defaults, formatting with `Intl`. */
export function createLabels(options: LabelOptions = {}): Labels {
  const locale = options.locale ?? "en"
  const timeZone = options.timeZone
  const messages = options.messages ?? {}
  const fallback = options.fallback ?? defaultLabels
  const text = (key: string): string | undefined =>
    own(messages, key) ?? own(fallback, key)

  return {
    locale,
    timeZone,
    t(key, params) {
      const template = text(key) ?? key
      return params === undefined ? template : interpolate(template, params)
    },
    has: (key) => text(key) !== undefined,
    formatNumber: (value, formatOptions) => new Intl.NumberFormat(locale, formatOptions).format(value),
    formatDate(value, formatOptions) {
      // A plain calendar date is a day, not an instant: format it in UTC so no time zone moves it.
      const isDay = typeof value === "string" && /^\d{4}-\d{2}-\d{2}$/.test(value)
      return new Intl.DateTimeFormat(locale, {
        dateStyle: "medium",
        timeZone: isDay ? "UTC" : timeZone,
        ...formatOptions,
      }).format(toDate(value))
    },
    formatDateTime: (value, formatOptions) =>
      new Intl.DateTimeFormat(locale, {dateStyle: "medium", timeStyle: "short", timeZone, ...formatOptions}).format(toDate(value)),
    formatRelativeTime: (value, now) => relativeTime(locale, toDate(value).getTime() - (now ?? Date.now())),
    formatMoney(amount, currency, moneyOptions) {
      const minorUnits = moneyOptions?.minorUnits ?? 2
      const value = moneyOptions?.fromMinorUnits === true ? amount / 10 ** minorUnits : amount
      return new Intl.NumberFormat(locale, {style: "currency", currency}).format(value)
    },
  }
}

const MINUTE = 60_000
const HOUR = 60 * MINUTE
const DAY = 24 * HOUR
const YEAR = 365 * DAY

const RELATIVE_UNITS: readonly (readonly [Intl.RelativeTimeFormatUnit, number])[] = [
  ["year", YEAR],
  ["month", YEAR / 12],
  ["day", DAY],
  ["hour", HOUR],
  ["minute", MINUTE],
]

function relativeTime(locale: string, difference: number): string {
  const distance = Math.abs(difference)
  // Two clocks are seldom equal to the second: a time just ahead of this one is not in the future.
  if (distance < MINUTE) return new Intl.RelativeTimeFormat(locale, {numeric: "auto"}).format(0, "second")
  // What is over has lasted so many whole units. What is to come counts the minute that began, or "in 90 days" would
  // read "in 89 days" a second after it was set.
  const counted = difference < 0 ? distance : Math.ceil(distance / MINUTE) * MINUTE
  const [unit, length] = RELATIVE_UNITS.find(([, unitLength]) => counted >= unitLength) ?? ["minute", MINUTE]
  // Always a number: 30 hours ago may be "yesterday" or the day before, which only a calendar knows.
  return new Intl.RelativeTimeFormat(locale, {numeric: "always"}).format(Math.sign(difference) * Math.floor(counted / length), unit)
}

function own(record: Readonly<Record<string, string>>, key: string): string | undefined {
  return Object.prototype.hasOwnProperty.call(record, key) ? record[key] : undefined
}

function interpolate(template: string, params: LabelParams): string {
  return template.replace(/\{([A-Za-z0-9_.-]+)\}/g, (match, name: string) =>
    Object.prototype.hasOwnProperty.call(params, name) ? String(params[name]) : match)
}

function toDate(value: string | number | Date): Date {
  return value instanceof Date ? value : new Date(value)
}
