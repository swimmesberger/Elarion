// The releases, the highest number of each kind first. One of which a rollout runs can neither be rolled out again nor deleted.
import {useState} from "react"
import {
  Button, QueryState, RelativeTime, Table, TableBody, TableCell, TableHead, TableHeader, TableRow, useConfirmDialog,
} from "@swimmesberger/elarion-ui"
import {useCanCall, useCommand, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useDeviceUpdatesClient} from "./generated/module-client.js"
import type {Release, Rollout} from "./types.js"
import {updatesErrorText} from "./errors.js"
import {Part} from "./Part.js"
import {StartDialog} from "./StartDialog.js"

export function ReleaseList({query, rollouts}: {
  readonly query: { readonly data: readonly Release[] | undefined; readonly error: unknown; readonly refetch: () => unknown }
  readonly rollouts: readonly Rollout[]
}) {
  const client = useDeviceUpdatesClient()
  const labels = useLabels()
  const {confirm, dialog} = useConfirmDialog()
  const [starting, setStarting] = useState<Release | undefined>(undefined)
  const mayStart = useCanCall(client, "deviceUpdates.rollouts.start").allowed
  const remove = useCommand(client, "deviceUpdates.releases.delete", {notifyErrors: false})
  const nameOf = (release: Release) => labels.t("deviceUpdates.rollouts.name", {kind: release.kind, version: release.version})
  const ask = (release: Release) => void confirm({
    title: labels.t("deviceUpdates.delete.title", {name: nameOf(release)}), description: "deviceUpdates.delete.description",
    confirmLabel: "deviceUpdates.delete.action", destructive: true,
  }, () => remove.submit({id: release.id}))
  const hasActions = mayStart || remove.allowed.allowed
  return (
    <Part title="deviceUpdates.releases">
      <QueryState query={query} message={updatesErrorText}>
        {(releases) => releases.length === 0 ? <p className="text-sm text-muted-foreground">{labels.t("deviceUpdates.releases.empty")}</p> : (
          <Table aria-label={labels.t("deviceUpdates.releases")}>
            <TableHeader>
              <TableRow>
                {(["version", "kind", "number", "models", "size", "createdAt"] as const).map((column) => (
                  <TableHead key={column}>{labels.t(`deviceUpdates.releases.${column}`)}</TableHead>
                ))}
                {hasActions && <TableHead><span className="sr-only">{labels.t("elarion.action.actions")}</span></TableHead>}
              </TableRow>
            </TableHeader>
            <TableBody>
              {releases.map((release) => {
                const isRunning = rollouts.some((rollout) => rollout.release.id === release.id && rollout.state === "Running")
                return (
                  <TableRow key={release.id}>
                    <TableCell className="font-mono text-xs font-medium">{release.version}</TableCell>
                    <TableCell>{release.kind}</TableCell>
                    <TableCell>{release.number}</TableCell>
                    <TableCell className="max-w-xs whitespace-normal wrap-anywhere">
                      {release.models.length === 0 ? labels.t("deviceUpdates.releases.models.all") : release.models.join(", ")}
                    </TableCell>
                    <TableCell>{labels.formatNumber(release.size / 1000, {style: "unit", unit: "kilobyte", maximumFractionDigits: 0})}</TableCell>
                    <TableCell><RelativeTime value={release.createdAt} exact/></TableCell>
                    {hasActions && (
                      <TableCell className="text-right">
                        {!isRunning && (
                          <span className="inline-flex gap-2">
                            {mayStart && (
                              <Button type="button" size="sm" variant="outline" onClick={() => setStarting(release)}>{labels.t("deviceUpdates.start.action")}</Button>
                            )}
                            {remove.allowed.allowed && (
                              <Button type="button" size="sm" variant="ghost" onClick={() => ask(release)}>{labels.t("deviceUpdates.delete.action")}</Button>
                            )}
                          </span>
                        )}
                      </TableCell>
                    )}
                  </TableRow>
                )
              })}
            </TableBody>
          </Table>
        )}
      </QueryState>
      {dialog}
      <StartDialog release={starting} name={starting === undefined ? "" : nameOf(starting)} onClose={() => setStarting(undefined)}/>
    </Part>
  )
}
