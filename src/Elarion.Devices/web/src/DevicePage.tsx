// One device: what it is and whether it is there, what its kind's panel shows or its status as it was reported, the state
// of its configuration, its commands and its history. Each part shows to a caller who may read it.
import {useState} from "react"
import {useQuery} from "@tanstack/react-query"
import {Alert, Fact, Facts, PageHeader, QueryState} from "@swimmesberger/elarion-ui"
import {ShellErrorBoundary, ShellLink, useCanCall, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useDevicesClient, type DeviceConfiguration, type DeviceDetails} from "./client.js"
import {CommandList} from "./CommandList.js"
import {DeviceActions} from "./DeviceActions.js"
import {useDeviceEvents, useFollowDevice} from "./follow.js"
import {Modules} from "./generated/vocabulary.js"
import {HistoryList} from "./HistoryList.js"
import {useKindContributions, useKindName} from "./kinds.js"
import {PairingDialog, type OpenCode} from "./PairingDialog.js"
import {Part} from "./Part.js"
import {devicesErrorText, DeviceTime, has, isMissing, Json, PresenceBadge, Refresh, StateBadge} from "./parts.js"

/** How often a device is read while a code is open, in a host that cannot tell the page that it paired. */
const PAIRING_READ_MS = 3_000

export function DevicePage({deviceId}: { readonly deviceId: string }) {
  const client = useDevicesClient()
  const labels = useLabels()
  const [pairing, setPairing] = useState(false)
  const [issued, setIssued] = useState<OpenCode | undefined>(undefined)
  const waits = pairing && issued !== undefined
  const events = useDeviceEvents()
  const params = {id: deviceId}
  const query = useQuery({
    queryKey: ["devices.get", params],
    queryFn: ({signal}) => client.call("devices.get", params, {signal}),
    refetchInterval: waits && events === undefined ? PAIRING_READ_MS : false,
  })
  useFollowDevice(deviceId, waits)
  const mayHistory = useCanCall(client, "devices.history").allowed
  const mayCommands = useCanCall(client, "devices.commands.list").allowed
  const device = query.data?.device
  return (
    <section>
      <PageHeader
        back={<ShellLink module={Modules.Devices} to="~/" className="hover:text-foreground">{labels.t("devices.detail.back")}</ShellLink>}
        title={device?.name ?? labels.t("devices.detail.title")}
        status={device !== undefined && <><StateBadge state={device.state}/><PresenceBadge presence={device.presence}/></>}
        description={<span className="font-mono text-xs wrap-anywhere">{deviceId}</span>}
        actions={
          <>
            <Refresh fetching={query.isFetching} onClick={() => void query.refetch()}/>
            {device !== undefined && <DeviceActions device={device} onPair={() => setPairing(true)}/>}
          </>
        }
      />
      <QueryState query={query} message={devicesErrorText}>
        {(details) => (
          <div className="flex flex-col gap-6">
            <DeviceNotes details={details}/>
            <Overview details={details}/>
            {has(details.configuration) && <Configuration configuration={details.configuration}/>}
            <Status details={details}/>
            {mayCommands && <CommandList deviceId={deviceId}/>}
            {mayHistory && <HistoryList deviceId={deviceId}/>}
          </div>
        )}
      </QueryState>
      {device !== undefined && (
        <PairingDialog device={device} isGone={isMissing(query.error)} open={pairing} onOpenChange={setPairing} issued={issued} onIssued={setIssued}/>
      )}
    </section>
  )
}

// What somebody has to do something about.
function DeviceNotes({details: {device}}: { readonly details: DeviceDetails }) {
  const labels = useLabels()
  return (
    <>
      {device.state === "Pending" && !has(device.refusal) && <Alert title={labels.t("devices.note.pending")}/>}
      {has(device.refusal) && (
        <Alert
          variant="warning"
          title={labels.t("devices.note.refused")}
          action={
            <ShellLink module={Modules.Devices} to="~/$deviceId" params={{deviceId: device.refusal.knownDeviceId}} className="underline underline-offset-4">
              {labels.t("devices.note.refused.open")}
            </ShellLink>
          }
        >
          <DeviceTime value={device.refusal.at}/>
        </Alert>
      )}
      {device.needsKind && <Alert variant="warning" title={labels.t("devices.note.needsKind")}/>}
    </>
  )
}

function Overview({details: {device}}: { readonly details: DeviceDetails }) {
  const labels = useLabels()
  const kindName = useKindName()
  const none = labels.t("devices.none")
  return (
    <Facts>
      <Fact label="devices.kind">{kindName(device.kind)}</Fact>
      <Fact label="devices.lastSeenAt"><DeviceTime value={device.lastSeenAt}/></Fact>
      <Fact label="devices.softwareVersion">{device.softwareVersion ?? none}</Fact>
      <Fact label="devices.hardwareModel">{device.hardwareModel ?? none}</Fact>
      <Fact label="devices.hardwareId"><span className="font-mono text-xs">{device.hardwareId ?? none}</span></Fact>
      {has(device.protocolVersion) && <Fact label="devices.protocolVersion">{device.protocolVersion}</Fact>}
      <Fact label="devices.startedAt">
        <DeviceTime value={device.startedAt}/>
        {has(device.restartReason) && <span className="text-muted-foreground"> · {device.restartReason}</span>}
      </Fact>
      <Fact label="devices.pairedAt"><DeviceTime value={device.pairedAt}/></Fact>
      <Fact label="devices.createdAt"><DeviceTime value={device.createdAt}/></Fact>
    </Facts>
  )
}

function Configuration({configuration}: { readonly configuration: DeviceConfiguration }) {
  const labels = useLabels()
  const {wanted, applied, appliedAt, failed, failedAt, error} = configuration
  const state = applied === wanted ? "current" : failed === wanted ? "failed" : "waits"
  return (
    <Part title="devices.configuration">
      <Alert
        variant={state === "current" ? "success" : state === "failed" ? "destructive" : "default"}
        data-configuration={state}
        title={labels.t(`devices.configuration.${state}`, {wanted})}
      >
        {state === "failed" && has(error) && <p className="whitespace-pre-wrap">{error}</p>}
        {state !== "current" && (
          <p>{has(applied) ? labels.t("devices.configuration.runs", {applied}) : labels.t("devices.configuration.none")}</p>
        )}
        {state !== "waits" && <DeviceTime value={state === "current" ? appliedAt : failedAt}/>}
      </Alert>
    </Part>
  )
}

// The panels of the application for the kind; without one the status as the device reported it.
function Status({details}: { readonly details: DeviceDetails }) {
  const {device, status, statusReportedAt, configuration} = details
  const labels = useLabels()
  const panels = useKindContributions(device.kind).filter((contribution) => contribution.panel !== undefined)
  if (panels.length > 0) return (
    <>
      {panels.map(({id, panel: Panel}) => Panel !== undefined && (
        <ShellErrorBoundary key={id}>
          <Panel device={device} status={status ?? undefined} statusReportedAt={statusReportedAt ?? undefined} configuration={configuration ?? undefined}/>
        </ShellErrorBoundary>
      ))}
    </>
  )
  return (
    <Part title="devices.status">
      {has(status) ? (
        <>
          <StatusMembers status={status}/>
          <p className="text-xs text-muted-foreground">{labels.t("devices.status.reported")} <DeviceTime value={statusReportedAt}/></p>
        </>
      ) : <p className="text-sm text-muted-foreground">{labels.t("devices.status.none")}</p>}
    </Part>
  )
}

function StatusMembers({status}: { readonly status: unknown }) {
  if (typeof status !== "object" || status === null || Array.isArray(status)) return <Json value={status}/>
  return (
    <Facts>
      {Object.entries(status).map(([member, value]) => (
        <Fact key={member} label={member}>{typeof value === "object" && value !== null ? <Json value={value}/> : String(value)}</Fact>
      ))}
    </Facts>
  )
}
