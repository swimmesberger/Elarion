// The commands that were sent to a device, newest first, with what became of each. One that was not sent yet can be
// cancelled; what a command does is the application's to permit, so its panel has the button that sends one.
import {Button, JsonBlock, QueryState, Table, TableBody, TableCell, TableHead, TableHeader, TableRow, useConfirmDialog} from "@swimmesberger/elarion-ui"
import {useCommand, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useDevicesClient} from "./generated/module-client.js"
import type {SentCommand} from "./types.js"
import {Part} from "./Part.js"
import {More, usePagedList} from "./pages.js"
import {CommandBadge, devicesErrorText, DeviceTime, has} from "./parts.js"

const PAGE = 10

export function CommandList({deviceId}: { readonly deviceId: string }) {
  const client = useDevicesClient()
  const labels = useLabels()
  const {confirm, dialog} = useConfirmDialog()
  const cancel = useCommand(client, "devices.commands.cancel", {notifyErrors: false})
  const list = usePagedList("devices.commands.list", {id: deviceId}, (before: number | undefined, signal) =>
    client.call("devices.commands.list", {id: deviceId, before, limit: PAGE}, {signal}))
  const ask = (command: SentCommand) => void confirm({
    title: "devices.commands.cancel.title", description: "devices.commands.cancel.description", confirmLabel: "devices.commands.cancel.action",
    destructive: true,
  }, () => cancel.submit({commandId: command.id}))
  return (
    <Part title="devices.commands">
      <QueryState query={list.query} message={devicesErrorText}>
        {(commands) => commands.length === 0 ? <p className="text-sm text-muted-foreground">{labels.t("devices.commands.empty")}</p> : (
          <Table aria-label={labels.t("devices.commands")}>
            <TableHeader>
              <TableRow>
                {(["name", "state", "createdAt", "endedAt", "outcome"] as const).map((column) => (
                  <TableHead key={column}>{labels.t(`devices.commands.${column}`)}</TableHead>
                ))}
                {cancel.allowed.allowed && <TableHead><span className="sr-only">{labels.t("elarion.action.actions")}</span></TableHead>}
              </TableRow>
            </TableHeader>
            <TableBody>
              {commands.map((command) => (
                <TableRow key={command.id}>
                  <TableCell className="font-mono text-xs">{command.name}</TableCell>
                  <TableCell><CommandBadge state={command.state}/></TableCell>
                  <TableCell><DeviceTime value={command.createdAt}/></TableCell>
                  <TableCell><DeviceTime value={command.endedAt}/></TableCell>
                  <TableCell className="max-w-sm whitespace-normal"><Outcome command={command}/></TableCell>
                  {cancel.allowed.allowed && (
                    <TableCell className="text-right">
                      {command.state === "Waiting" && (
                        <Button type="button" size="sm" variant="outline" onClick={() => ask(command)}>{labels.t("devices.commands.cancel.action")}</Button>
                      )}
                    </TableCell>
                  )}
                </TableRow>
              ))}
            </TableBody>
          </Table>
        )}
      </QueryState>
      <div><More list={list} label="devices.commands.more"/></div>
      {dialog}
    </Part>
  )
}

function Outcome({command}: { readonly command: SentCommand }) {
  const labels = useLabels()
  return (
    <div className="flex flex-col gap-1">
      {has(command.error) && <span className="whitespace-pre-wrap">{command.error}</span>}
      <details>
        <summary className="cursor-pointer text-xs text-muted-foreground">{labels.t("devices.commands.details")}</summary>
        <div className="mt-1 flex flex-col gap-1">
          <JsonBlock aria-label={labels.t("devices.commands.arguments")} value={command.arguments}/>
          {has(command.result) && <JsonBlock aria-label={labels.t("devices.commands.result")} value={command.result}/>}
        </div>
      </details>
    </div>
  )
}
