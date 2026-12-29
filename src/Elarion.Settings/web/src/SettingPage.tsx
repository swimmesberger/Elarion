// One setting: the value in force and where it comes from, what is to know about it, and the form that changes it, for a
// caller who may and a setting that this page changes (spec 0163, FR-030 to FR-032).
import {useState} from "react"
import {useQueryClient} from "@tanstack/react-query"
import {
  Alert, Button, ConfirmDialog, CopyButton, EmptyState, Fact, Facts, PageHeader, QueryState, RelatedLinks,
} from "@swimmesberger/elarion-ui"
import {valueLimits} from "@swimmesberger/elarion-ui-headless"
import {ShellLink, useCommand, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {Badges} from "./Badges.js"
import {ChangeForm} from "./ChangeForm.js"
import {useSettingsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"
import type {Setting} from "./types.js"
import {useSettings} from "./use-settings.js"
import {Value} from "./Value.js"
import {descriptionOf, has, moduleOf, refusalText, titleOf} from "./words.js"

export function SettingPage({settingKey}: { readonly settingKey: string }) {
  const labels = useLabels()
  const query = useSettings()
  const setting = query.data?.settings.find(({key}) => key === settingKey)
  return (
    <section>
      <PageHeader
        back={<ShellLink module={Modules.Settings} to="~/" className="hover:text-foreground">{labels.t("settings.back")}</ShellLink>}
        title={setting === undefined ? settingKey : titleOf(labels, setting)}
        status={setting !== undefined && <span className="flex flex-wrap gap-1"><Badges setting={setting}/></span>}
        description={setting !== undefined && descriptionOf(labels, setting)}
      />
      <QueryState query={query} message={refusalText}>
        {() => setting === undefined
          ? <EmptyState title={labels.t("settings.unknown", {key: settingKey})} description={labels.t("settings.unknown.why")}/>
          : <Details key={setting.key} setting={setting}/>}
      </QueryState>
    </section>
  )
}

function Details({setting}: { readonly setting: Setting }) {
  const labels = useLabels()
  const {key, module, field, source, access, changedAt, configurationKey, environmentVariable, isOutOfLimits, unreadableReason} = setting
  const limits = field.kind === "Record" ? undefined : valueLimits(field, labels)
  const text = (name: string) => labels.t(`settings.${name}`)
  return (
    <div className="flex flex-col gap-6">
      {access === "Pinned" && <Alert title={text("pinned")}><p>{text("pinned.why")}</p></Alert>}
      {access === "ModuleOnly" && <Alert title={text("moduleOnly")}><p>{text("moduleOnly.why")}</p></Alert>}
      {isOutOfLimits && <Alert variant="warning" title={text("outOfLimits")}><p>{text("outOfLimits.why")}</p></Alert>}
      {has(unreadableReason) && (
        <Alert variant="destructive" title={text("unreadable")}>
          <p>{unreadableReason}</p>
          {access === "Editable" && <p>{text("unreadable.repair")}</p>}
        </Alert>
      )}
      <Facts>
        {!has(unreadableReason) && <Fact label="settings.value"><Value setting={setting}/></Fact>}
        {limits !== undefined && <Fact label="settings.limits">{limits}</Fact>}
        <Fact label="settings.source">{labels.t(`settings.source.${source}`)}</Fact>
        {has(changedAt) && <Fact label="settings.changedAt"><time dateTime={changedAt}>{labels.formatDateTime(changedAt)}</time></Fact>}
        {has(configurationKey) && <Copied name="configurationKey">{configurationKey}</Copied>}
        {has(environmentVariable) && <Copied name="environmentVariable">{environmentVariable}</Copied>}
        <Fact label="settings.key"><span className="font-mono text-xs">{key}</span> · {moduleOf(labels, module)}</Fact>
      </Facts>
      {access === "Editable" && <Actions setting={setting}/>}
      <RelatedLinks resource="settings" id={key}/>
    </div>
  )
}

function Copied({name, children}: { readonly name: "configurationKey" | "environmentVariable"; readonly children: string }) {
  return (
    <Fact label={`settings.${name}`} action={<CopyButton text={children} what={`settings.copy.${name}`}/>}>
      <span className="font-mono text-xs">{children}</span>
    </Fact>
  )
}

function Actions({setting}: { readonly setting: Setting }) {
  const client = useSettingsClient()
  const labels = useLabels()
  const [changing, setChanging] = useState(false)
  const [resetting, setResetting] = useState(false)
  // The form and the dialog show a refusal. It is about what the setting is by now, which the page then has to show.
  const queries = useQueryClient()
  const refused = {notifyErrors: false, onError: () => void queries.invalidateQueries({queryKey: ["settings.list"]})}
  const set = useCommand(client, "settings.set", {...refused, successMessage: "settings.saved"})
  const reset = useCommand(client, "settings.reset", {...refused, successMessage: "settings.reset.done"})
  if (changing) {
    return <ChangeForm setting={setting} command={set} onDone={() => {
      set.reset()
      setChanging(false)
    }}/>
  }
  const mayReset = reset.allowed.allowed && setting.version > 0
  if (!set.allowed.allowed && !mayReset) return null
  return (
    <div className="flex flex-wrap gap-2">
      {set.allowed.allowed && (
        <Button type="button" size="sm" onClick={() => setChanging(true)}>
          {labels.t(setting.isSecret && setting.hasValue ? "settings.replace" : "settings.change")}
        </Button>
      )}
      {mayReset && <Button type="button" size="sm" variant="outline" onClick={() => setResetting(true)}>{labels.t("settings.reset")}</Button>}
      <ConfirmDialog
        open={resetting} onOpenChange={setResetting}
        request={{title: "settings.reset.title", description: "settings.reset.what", confirmLabel: "settings.reset"}}
        onConfirm={() => reset.submit({key: setting.key, version: setting.version})}
      />
    </div>
  )
}
