// What the page shows in words: a resource, an operation and a field by the application's label where it has one, a person by
// name, a record as a link to its page.
import {classifyError, type Labels} from "@swimmesberger/elarion-ui-headless"
import {Badge} from "@swimmesberger/elarion-ui"
import {RecordLink, ShellLink, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {pathTo} from "./address.js"
import {Modules} from "./generated/vocabulary.js"
import type {Outcome, TrailChange, TrailItem} from "./types.js"

export function has<T>(value: T | null | undefined): value is T {
  return value !== null && value !== undefined
}

/** What to say for a refusal whose kind says too little. */
export const refusalText = (error: unknown) =>
  has(error) && classifyError(error).code === "audit_trail.tenant_required" ? "auditTrail.tenantRequired" : undefined

const own = (labels: Labels, group: "resource" | "action" | "field", name: string) =>
  labels.has(`audit.${group}.${name}`) ? labels.t(`audit.${group}.${name}`) : undefined

export const resourceName = (labels: Labels, name: string) => own(labels, "resource", name) ?? name
export const actionName = (labels: Labels, name: string) => own(labels, "action", name) ?? name
export const fieldName = (labels: Labels, {entity, property}: Pick<TrailChange, "entity" | "property">) =>
  own(labels, "field", `${entity}.${property}`) ?? own(labels, "field", property) ?? property

const LINK = "underline-offset-4 hover:underline"
const VARIANTS = {Succeeded: "success", Failed: "destructive", Denied: "warning"} as const satisfies Record<Outcome, string>

export function OutcomeBadge({outcome}: { readonly outcome: Outcome }) {
  const labels = useLabels()
  return <Badge variant={VARIANTS[outcome]} data-outcome={outcome}>{labels.t(`auditTrail.outcome.${outcome}`)}</Badge>
}

/** Who it was, as a link to their entries. */
export function Person({item: {userId, userName}}: { readonly item: Pick<TrailItem, "userId" | "userName"> }) {
  const labels = useLabels()
  if (!has(userId)) return <span className="text-muted-foreground">{labels.t("auditTrail.nobody")}</span>
  const name = userName ?? userId
  return (
    <ShellLink module={Modules.AuditTrail} to={pathTo({user: userId})} className={LINK} title={labels.t("auditTrail.person.entries", {name})}>
      {name}
    </ShellLink>
  )
}

/** A record: its type and its id, which is a link where a module has a page for it that the person may open. */
export function RecordName({resource, id}: { readonly resource: string | null | undefined; readonly id: string | null | undefined }) {
  const labels = useLabels()
  if (!has(resource)) return <>{id ?? labels.t("auditTrail.none")}</>
  return (
    <span className="inline-flex flex-wrap items-baseline gap-x-1.5">
      <span>{resourceName(labels, resource)}</span>
      {has(id) && <span className="font-mono text-xs wrap-anywhere"><RecordLink resource={resource} id={id} className={LINK}/></span>}
    </span>
  )
}
