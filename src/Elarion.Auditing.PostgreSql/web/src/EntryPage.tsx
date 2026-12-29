// One entry of the audit trail with the changed values, its details and its seal, and the ways on: to the record, to the
// person's entries, to what else exists about the record and the trace.
import {useQuery} from "@tanstack/react-query"
import {ShieldAlert, ShieldCheck} from "lucide-react"
import {
  Alert, CopyButton, Fact, Facts, PageHeader, QueryState, RelatedLinks, Table, TableBody, TableCell, TableHead, TableHeader, TableRow,
} from "@swimmesberger/elarion-ui"
import {ShellLink, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useAuditTrailClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"
import {actionName, fieldName, has, OutcomeBadge, Person, RecordName, refusalText} from "./names.js"
import type {TrailChange, TrailEntry} from "./types.js"

export function EntryPage({entryId}: { readonly entryId: string }) {
  const client = useAuditTrailClient()
  const labels = useLabels()
  const params = {id: entryId}
  // An entry does not change, and every read leaves another one: it is read once.
  const query = useQuery({
    queryKey: ["auditTrail.get", params],
    queryFn: ({signal}) => client.call("auditTrail.get", params, {signal}),
    staleTime: Number.POSITIVE_INFINITY,
  })
  const item = query.data?.item
  return (
    <section>
      <PageHeader
        back={<ShellLink module={Modules.AuditTrail} to="~/" className="hover:text-foreground">{labels.t("auditTrail.entry.back")}</ShellLink>}
        title={item === undefined ? labels.t("auditTrail.entry.title") : actionName(labels, item.action)}
        status={item !== undefined && <OutcomeBadge outcome={item.outcome}/>}
        description={<span className="font-mono text-xs wrap-anywhere">{entryId}</span>}
      />
      <QueryState query={query} message={refusalText}>{(entry) => <Entry entry={entry}/>}</QueryState>
    </section>
  )
}

function Entry({entry: {item, changes, details, unreadable, seal}}: { readonly entry: TrailEntry }) {
  const labels = useLabels()
  const shown = Object.entries((details ?? {}) as Readonly<Record<string, string>>)
  return (
    <div className="flex flex-col gap-6">
      {seal.state === "Broken" && (
        <Alert role="alert" variant="destructive" icon={<ShieldAlert aria-hidden/>} title={labels.t("auditTrail.seal.Broken")}>
          <p>{labels.t("auditTrail.seal.Broken.description", sealParams(labels.formatDateTime, seal))}</p>
        </Alert>
      )}
      {unreadable && (
        <Alert role="alert" variant="destructive" title={labels.t("auditTrail.entry.unreadable")}>
          <p>{labels.t("auditTrail.entry.unreadable.description")}</p>
        </Alert>
      )}
      <Facts>
        <Fact label="auditTrail.column.at"><time dateTime={item.occurredAt}>{labels.formatDateTime(item.occurredAt, {timeStyle: "long"})}</time></Fact>
        <Fact label="auditTrail.column.person">
          <Person item={item}/>
          {has(item.userName) && <span className="block font-mono text-xs text-muted-foreground wrap-anywhere">{item.userId}</span>}
        </Fact>
        <Fact label="auditTrail.column.action"><span className="font-mono text-xs">{item.action}</span></Fact>
        <Fact label="auditTrail.column.record"><RecordName resource={item.resource} id={item.resourceId}/></Fact>
        {has(item.parentResource) && <Fact label="auditTrail.entry.parent"><RecordName resource={item.parentResource} id={item.parentResourceId}/></Fact>}
        {has(item.errorKind) && <Fact label="auditTrail.entry.error"><span className="font-mono text-xs">{item.errorKind}</span></Fact>}
        {has(item.module) && <Fact label="auditTrail.entry.module">{item.module}</Fact>}
        {has(item.tenantId) && <Fact label="auditTrail.entry.tenant">{item.tenantId}</Fact>}
        {has(item.traceId) && (
          <Fact label="auditTrail.entry.trace" action={<CopyButton text={item.traceId} what="auditTrail.entry.trace.what"/>}>
            <span className="font-mono text-xs wrap-anywhere">{item.traceId}</span>
          </Fact>
        )}
        <Fact label="auditTrail.seal"><Seal seal={seal}/></Fact>
      </Facts>
      <RelatedLinks resource={item.resource} id={item.resourceId} traceId={item.traceId} at={item.occurredAt}/>
      <Changes changes={changes}/>
      {shown.length > 0 && (
        <section aria-label={labels.t("auditTrail.details")} className="flex flex-col gap-2">
          <h2 className="text-sm font-medium">{labels.t("auditTrail.details")}</h2>
          <Facts>
            {shown.map(([name, value]) => <Fact key={name} label={name}><span className="whitespace-pre-wrap">{value}</span></Fact>)}
          </Facts>
        </section>
      )}
    </div>
  )
}

type SealValue = TrailEntry["seal"]

function sealParams(time: (value: string) => string, {number, sealedAt}: SealValue) {
  return {number: number ?? "?", time: has(sealedAt) ? time(sealedAt) : "?"}
}

function Seal({seal}: { readonly seal: SealValue }) {
  const labels = useLabels()
  return (
    <div data-seal={seal.state} className="flex flex-col gap-1">
      <span className="inline-flex items-start gap-1.5">
        {seal.state === "Holds" && <ShieldCheck className="mt-0.5 size-4 shrink-0 text-success" aria-hidden/>}
        {labels.t(`auditTrail.seal.${seal.state}`, sealParams(labels.formatDateTime, seal))}
      </span>
      {seal.tenantNotCovered && <span className="text-muted-foreground">{labels.t("auditTrail.seal.tenantNotCovered")}</span>}
    </div>
  )
}

function Changes({changes}: { readonly changes: readonly TrailChange[] }) {
  const labels = useLabels()
  const title = labels.t("auditTrail.changes")
  const value = (text: string | null | undefined) => has(text)
    ? <span className="whitespace-pre-wrap wrap-anywhere">{text}</span>
    : <span className="text-muted-foreground">{labels.t("auditTrail.none")}</span>
  return (
    <section aria-label={title} className="flex flex-col gap-2">
      <h2 className="text-sm font-medium">{title}</h2>
      {changes.length === 0 ? <p className="text-sm text-muted-foreground">{labels.t("auditTrail.changes.none")}</p> : (
        <Table aria-label={title}>
          <TableHeader>
            <TableRow>
              {(["entity", "field", "before", "after"] as const).map((column) => <TableHead key={column}>{labels.t(`auditTrail.changes.${column}`)}</TableHead>)}
            </TableRow>
          </TableHeader>
          <TableBody>
            {changes.map((change, index) => (
              // An entry's changes never move, and two of them may be of the same field.
              <TableRow key={index}>
                <TableCell className="max-w-xs whitespace-normal">
                  {change.entity}
                  {has(change.entityId) && <span className="block font-mono text-xs text-muted-foreground wrap-anywhere">{change.entityId}</span>}
                </TableCell>
                <TableCell>{change.property === "" ? labels.t(`auditTrail.changes.${change.kind}`) : fieldName(labels, change)}</TableCell>
                <TableCell className="max-w-sm whitespace-normal">{value(change.oldValue)}</TableCell>
                <TableCell className="max-w-sm whitespace-normal">
                  {change.property !== "" && !has(change.oldValue) && !has(change.newValue)
                    // A change that keeps its values to itself, such as a secret's, still says what happened.
                    ? <span className="text-muted-foreground">{labels.t(`auditTrail.changes.withoutValue.${change.kind}`)}</span>
                    : value(change.newValue)}
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      )}
    </section>
  )
}
