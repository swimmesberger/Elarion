// Each rollout: how far it is, by which rule it goes, and why devices failed. Stopping and resuming ask first.
import {useState, type ReactNode} from "react"
import {useQuery} from "@tanstack/react-query"
import {
  Badge, Button, Progress, QueryState, RelatedLinks, RelativeTime, Table, TableBody, TableCell, TableHead, TableHeader, TableRow, useConfirmDialog,
} from "@swimmesberger/elarion-ui"
import {RecordLink, useCanCall, useCommand, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useDeviceUpdatesClient} from "./generated/module-client.js"
import type {Rollout} from "./types.js"
import {updatesErrorText} from "./errors.js"
import {Part} from "./Part.js"

const STATES = {Running: "success", Stopped: "outline", Failed: "destructive"} as const satisfies Record<Rollout["state"], string>

interface ListQuery<T> {
  readonly data: readonly T[] | undefined
  readonly error: unknown
  readonly refetch: () => unknown
}

export function RolloutList({query}: { readonly query: ListQuery<Rollout> }) {
  const labels = useLabels()
  return (
    <Part title="deviceUpdates.rollouts">
      <QueryState query={query} message={updatesErrorText}>
        {(rollouts) => rollouts.length === 0
          ? <p className="text-sm text-muted-foreground">{labels.t("deviceUpdates.rollouts.empty")}</p>
          : <ul className="flex flex-col gap-3">{rollouts.map((rollout) => <RolloutItem key={rollout.id} rollout={rollout}/>)}</ul>}
      </QueryState>
    </Part>
  )
}

function RolloutItem({rollout}: { readonly rollout: Rollout }) {
  const client = useDeviceUpdatesClient()
  const labels = useLabels()
  const {confirm, dialog} = useConfirmDialog()
  const [showsFailures, setShowsFailures] = useState(false)
  const stop = useCommand(client, "deviceUpdates.rollouts.stop", {notifyErrors: false})
  const resume = useCommand(client, "deviceUpdates.rollouts.resume", {notifyErrors: false})
  const mayReadFailures = useCanCall(client, "deviceUpdates.rollouts.failures").allowed
  const {release, options, progress} = rollout
  const name = labels.t("deviceUpdates.rollouts.name", {kind: release.kind, version: release.version})
  const all = progress.updated + progress.others
  const ask = (action: "stop" | "resume") => void confirm({
    title: labels.t(`deviceUpdates.${action}.title`, {name}), description: `deviceUpdates.${action}.description`,
    confirmLabel: `deviceUpdates.${action}.action`, destructive: action === "stop",
  }, () => (action === "stop" ? stop : resume).submit({id: rollout.id}))
  const isRunning = rollout.state === "Running"
  const first = options.firstDevices.length > 0 ? options.firstDevices.length : options.first
  return (
    <li aria-label={name} className="flex flex-col gap-3 rounded-lg border p-4">
      <div className="flex flex-wrap items-center gap-2">
        <h3 className="font-medium wrap-anywhere">{name}</h3>
        <Badge variant={STATES[rollout.state]} data-state={rollout.state}>{labels.t(`deviceUpdates.rollouts.state.${rollout.state}`)}</Badge>
        <span className="ml-auto flex gap-2">
          {isRunning && stop.allowed.allowed && (
            <Button type="button" size="sm" variant="outline" onClick={() => ask("stop")}>{labels.t("deviceUpdates.stop.action")}</Button>
          )}
          {!isRunning && resume.allowed.allowed && (
            <Button type="button" size="sm" variant="outline" onClick={() => ask("resume")}>{labels.t("deviceUpdates.resume.action")}</Button>
          )}
        </span>
      </div>
      <Progress value={progress.updated} max={Math.max(all, 1)} aria-label={labels.t("deviceUpdates.rollouts.progress", {name})}/>
      <dl className="grid grid-cols-2 gap-3 sm:grid-cols-5">
        {(["updated", "updating", "failed", "others"] as const).map((count) => (
          <Count key={count} label={`deviceUpdates.rollouts.${count}`}>{labels.formatNumber(progress[count])}</Count>
        ))}
        <Count label="deviceUpdates.rollouts.started"><RelativeTime value={rollout.createdAt}/></Count>
      </dl>
      <p className="text-sm text-muted-foreground">
        {labels.t(first > 0 ? "deviceUpdates.rollouts.rule.first" : "deviceUpdates.rollouts.rule.all", {
          count: first, atOnce: options.atOnce, stopAfter: options.stopAfter,
        })}
        {options.window !== null && options.window !== undefined && <> {labels.t("deviceUpdates.rollouts.window", {
          from: options.window.from.slice(0, 5), to: options.window.to.slice(0, 5), timeZone: options.window.timeZone,
        })}</>}
      </p>
      <RelatedLinks resource="deviceUpdates.rollouts" id={rollout.id}/>
      {mayReadFailures && (progress.failed > 0 || showsFailures) && (
        <div className="flex flex-col items-start gap-2">
          <Button type="button" size="sm" variant="outline" aria-expanded={showsFailures} onClick={() => setShowsFailures(!showsFailures)}>
            {labels.t(showsFailures ? "deviceUpdates.failures.close" : "deviceUpdates.failures.open")}
          </Button>
          {showsFailures && <Failures rollout={rollout}/>}
        </div>
      )}
      {dialog}
    </li>
  )
}

function Count({label, children}: { readonly label: string; readonly children: ReactNode }) {
  const labels = useLabels()
  return (
    <div>
      <dt className="text-xs text-muted-foreground">{labels.t(label)}</dt>
      <dd className="font-medium tabular-nums">{children}</dd>
    </div>
  )
}

function Failures({rollout}: { readonly rollout: Rollout }) {
  const client = useDeviceUpdatesClient()
  const labels = useLabels()
  // The number is part of the key, so that a new failure is read when the rollout is.
  const failures = useQuery({
    queryKey: ["deviceUpdates.rollouts.failures", {id: rollout.id}, rollout.progress.failed],
    queryFn: async ({signal}) => (await client.call("deviceUpdates.rollouts.failures", {id: rollout.id}, {signal})).items,
  })
  return (
    <QueryState query={failures} message={updatesErrorText}>
      {(items) => items.length === 0 ? <p className="text-sm text-muted-foreground">{labels.t("deviceUpdates.failures.empty")}</p> : (
        <Table aria-label={labels.t("deviceUpdates.failures")}>
          <TableHeader>
            <TableRow>
              {(["device", "error", "at"] as const).map((column) => <TableHead key={column}>{labels.t(`deviceUpdates.failures.${column}`)}</TableHead>)}
            </TableRow>
          </TableHeader>
          <TableBody>
            {items.map((failure) => (
              <TableRow key={failure.deviceId}>
                <TableCell className="max-w-xs whitespace-normal">
                  <span className="wrap-anywhere">
                    <RecordLink resource="devices" id={failure.deviceId} className="underline-offset-4 hover:underline">{failure.deviceName}</RecordLink>
                  </span>
                  <span className="block font-mono text-xs text-muted-foreground wrap-anywhere">{failure.deviceId}</span>
                </TableCell>
                <TableCell className="max-w-md whitespace-pre-wrap wrap-anywhere">{failure.error}</TableCell>
                <TableCell><RelativeTime value={failure.at} exact/></TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      )}
    </QueryState>
  )
}
