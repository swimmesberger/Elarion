// Whether the trail is sealed, how long an entry is kept and how far it reaches. Every call leaves an entry, so it is read once.
import {useQuery} from "@tanstack/react-query"
import {formatTimeSpan, type Labels} from "@swimmesberger/elarion-ui-headless"
import {useCanCall, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useAuditTrailClient} from "./generated/module-client.js"
import {has} from "./names.js"
import type {TrailStatus} from "./types.js"

export function Status() {
  const client = useAuditTrailClient()
  const labels = useLabels()
  const query = useQuery({
    queryKey: ["auditTrail.status", {}],
    queryFn: ({signal}) => client.call("auditTrail.status", {}, {signal}),
    enabled: useCanCall(client, "auditTrail.status").allowed,
    staleTime: Number.POSITIVE_INFINITY,
  })
  if (query.data === undefined) return null
  return <p className="mb-4 text-sm text-muted-foreground">{sentences(labels, query.data).join(" ")}</p>
}

function sentences(labels: Labels, {sealed, retainFor, extent}: TrailStatus): string[] {
  const time = labels.formatDateTime
  return [
    labels.t(sealed ? "auditTrail.status.sealed" : "auditTrail.status.notSealed"),
    ...(has(extent) && has(extent.newestSealAt) ? [labels.t("auditTrail.status.newestSeal", {time: time(extent.newestSealAt)})] : []),
    ...(has(extent) && has(extent.oldestWaitingAt)
      ? [labels.t("auditTrail.status.waiting", {count: labels.formatNumber(extent.waiting), time: time(extent.oldestWaitingAt)})] : []),
    has(retainFor)
      ? labels.t("auditTrail.status.retained", {time: formatTimeSpan(retainFor, labels, "long")})
      : labels.t("auditTrail.status.retained.forever"),
    ...(has(extent) && has(extent.oldestAt) ? [labels.t("auditTrail.status.oldest", {time: time(extent.oldestAt)})] : []),
  ]
}
