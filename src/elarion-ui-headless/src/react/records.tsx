// What modules know of each other's records (ADR-0317): which page shows a record of a resource, and what else exists
// about a record or a trace. A module contributes both as data; the components here render them on any page, without a look.
import type {ReactNode} from "react"
import {defineExtensionPoint, type Contribution} from "@swimmesberger/elarion-contributions"
import {useOptionalContributions} from "@swimmesberger/elarion-contributions/react"
import {ShellLink, useLabels, type ShellIcon} from "./shell.js"

/** The page of a module that shows one record of a resource. */
export interface RecordPage {
  /** The resource, as the operations on it name it (`jobs`, `invoices`): what an audit entry holds. */
  readonly resource: string
  /**
   * The page's address with `$id` where the record's id goes: absolute in the application, or relative to the
   * contributing module's routes (`"~/$id"`).
   */
  readonly to: string
}

/** What a page can know of the record it shows: the placeholders of a {@link RelatedLink}'s address. */
export type RelatedFact = "resource" | "id" | "trace" | "from" | "before"

/** A page of a module that shows something about any record or any trace, such as the audit entries of it. */
export interface RelatedLink {
  /** Label key. */
  readonly label: string
  readonly icon?: ShellIcon
  /**
   * The page's address with its placeholders, absolute or relative to the contributing module's routes:
   * `"~/?resource=$resource&id=$id"`. `$trace` is a trace id; `$from` and `$before` are a time around the record.
   */
  readonly to: string
  /** What the address needs. The link is shown only for a record of which all of it is known. */
  readonly needs: readonly RelatedFact[]
}

/** Which page shows a record of a resource. */
export const shellRecordPages = defineExtensionPoint<RecordPage>("elarion.shell.record-pages", {paths: ["to"]})
/** What else exists about a record or a trace. */
export const shellRelatedLinks = defineExtensionPoint<RelatedLink>("elarion.shell.related-links", {paths: ["to"]})

const PLACEHOLDER = /\$(resource|id|trace|from|before)\b/g

function fill(to: string, facts: Partial<Record<RelatedFact, string>>): string {
  return to.replace(PLACEHOLDER, (whole, name: RelatedFact) => {
    const value = facts[name]
    return value === undefined ? whole : encodeURIComponent(value)
  })
}

/** The props of {@link RecordLink}. */
export interface RecordLinkProps {
  readonly resource: string
  readonly id: string
  /** What the link says; the id when omitted. */
  readonly children?: ReactNode
  /** The class of the link; not of the text shown where there is no page. */
  readonly className?: string
}

/**
 * A record by its resource and id: a link to the page that shows it where a module contributed one to
 * {@link shellRecordPages} that the person may open, and the text otherwise.
 */
export function RecordLink({resource, id, children, className}: RecordLinkProps) {
  const page = useOptionalContributions(shellRecordPages).find((candidate) => candidate.resource === resource)
  if (page === undefined) return <>{children ?? id}</>
  return <ShellLink to={fill(page.to, {id})} className={className}>{children ?? id}</ShellLink>
}

/** What a page knows of the record it shows. Each part is optional; a link shows when what it needs is there. */
export interface RelatedRecord {
  readonly resource?: string | null
  readonly id?: string | null
  readonly traceId?: string | null
  /** When it happened, an ISO instant: a link that needs a time looks from an hour before to a day after. */
  readonly at?: string | null
}

const HOUR = 3_600_000

/** The links about a record, in their order, with the address filled in. */
export function useRelatedLinks(record: RelatedRecord): readonly Contribution<RelatedLink>[] {
  const links = useOptionalContributions(shellRelatedLinks)
  const at = typeof record.at === "string" ? Date.parse(record.at) : Number.NaN
  const facts: Partial<Record<RelatedFact, string>> = {
    resource: record.resource ?? undefined,
    // An id says something only together with its resource.
    id: record.resource === undefined || record.resource === null ? undefined : record.id ?? undefined,
    trace: record.traceId ?? undefined,
    from: Number.isNaN(at) ? undefined : new Date(at - HOUR).toISOString(),
    before: Number.isNaN(at) ? undefined : new Date(at + 24 * HOUR).toISOString(),
  }
  return links
    .filter((link) => link.needs.every((need) => facts[need] !== undefined))
    .map((link) => ({...link, to: fill(link.to, facts)}))
}

/** The props of {@link RelatedLinks}: what the page knows, and the classes of the list and of each link. */
export interface RelatedLinksProps extends RelatedRecord {
  readonly className?: string
  readonly linkClassName?: string
}

/**
 * What else exists about a record: the links modules contributed to {@link shellRelatedLinks} whose needs are met and
 * that the person may open. Renders nothing when there is none, so any detail page can place it.
 *
 * @example
 * ```tsx
 * <RelatedLinks resource="invoices" id={invoice.id}/>
 * ```
 */
export function RelatedLinks({className, linkClassName, ...record}: RelatedLinksProps) {
  const labels = useLabels()
  const links = useRelatedLinks(record)
  if (links.length === 0) return null
  return (
    <ul className={className} aria-label={labels.t("elarion.related.label")}>
      {links.map((link) => (
        <li key={link.id}>
          <ShellLink to={link.to} className={linkClassName}>
            {link.icon !== undefined && <link.icon className="size-4" aria-hidden/>}
            {labels.t(link.label)}
          </ShellLink>
        </li>
      ))}
    </ul>
  )
}
