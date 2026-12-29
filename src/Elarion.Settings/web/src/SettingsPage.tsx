// The settings of the application's modules, by module, with the value in force and where it comes from (spec 0163, FR-030).
import {useEffect, useRef, useState} from "react"
import {SlidersHorizontal} from "lucide-react"
import {Badge, Button, EmptyState, Input, PageHeader, QueryState} from "@swimmesberger/elarion-ui"
import {ShellLink, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {Modules} from "./generated/vocabulary.js"
import {Badges} from "./Badges.js"
import type {Setting} from "./types.js"
import {useSettings} from "./use-settings.js"
import {descriptionOf, matches, moduleOf, refusalText, summaryOf, titleOf} from "./words.js"

const HOW_TO_DECLARE = "https://elarion.wimmesberger.dev/docs/concepts/settings"

export function SettingsPage({search, onSearch}: {
  readonly search: string | undefined
  /** Moves to the page with another search text in its address. */
  readonly onSearch: (search: string | undefined) => void
}) {
  const labels = useLabels()
  const query = useSettings()
  const [text, setText] = useSearchText(search, onSearch)
  return (
    <section>
      <PageHeader title={labels.t("settings.title")} description={labels.t("settings.intro")}/>
      <QueryState query={query} message={refusalText}>
        {({settings}) => settings.length === 0
          ? (
            <EmptyState
              icon={SlidersHorizontal} title={labels.t("settings.none")}
              action={
                <a href={HOW_TO_DECLARE} target="_blank" rel="noreferrer" className="text-sm underline underline-offset-4">
                  {labels.t("settings.none.how")}
                </a>
              }
            />
          )
          : <Found settings={settings} text={text} onText={setText}/>}
      </QueryState>
    </section>
  )
}

function Found({settings, text, onText}: { readonly settings: readonly Setting[]; readonly text: string; readonly onText: (text: string) => void }) {
  const labels = useLabels()
  const shown = settings.filter((setting) => matches(labels, setting, text))
  // The server orders them by module, those of the application first.
  const modules = [...new Set(shown.map(({module}) => module ?? null))]
  return (
    <div className="flex flex-col gap-6">
      <div role="search" className="flex flex-wrap items-center gap-3">
        <Input
          type="search" className="max-w-sm" aria-label={labels.t("settings.search")} placeholder={labels.t("settings.search")}
          value={text} onChange={(event) => onText(event.target.value)}
        />
        <p role="status" className="text-sm text-muted-foreground">
          {labels.t("settings.count", {count: labels.formatNumber(shown.length), total: labels.formatNumber(settings.length)})}
        </p>
      </div>
      {shown.length === 0 && (
        <EmptyState
          title={labels.t("settings.noMatch", {search: text.trim()})}
          action={<Button type="button" variant="outline" size="sm" onClick={() => onText("")}>{labels.t("settings.search.clear")}</Button>}
        />
      )}
      {modules.map((module) => {
        const name = moduleOf(labels, module)
        return (
          <section key={module ?? ""} aria-label={name} className="flex flex-col gap-2">
            <h2 className="text-sm font-medium">{name}</h2>
            <ul className="divide-y rounded-lg border">
              {shown.filter((setting) => (setting.module ?? null) === module).map((setting) => <Row key={setting.key} setting={setting}/>)}
            </ul>
          </section>
        )
      })}
    </div>
  )
}

function Row({setting}: { readonly setting: Setting }) {
  const labels = useLabels()
  const title = titleOf(labels, setting)
  const description = descriptionOf(labels, setting)
  return (
    <li className="grid gap-x-6 gap-y-1 px-4 py-3 text-sm sm:grid-cols-[minmax(0,3fr)_minmax(0,2fr)]">
      <div className="min-w-0">
        <ShellLink
          module={Modules.Settings} to="~/$settingKey" params={{settingKey: setting.key}}
          className="font-medium wrap-anywhere underline-offset-4 hover:underline"
        >
          {title}
        </ShellLink>
        {title !== setting.key && <span className="ml-2 font-mono text-xs text-muted-foreground wrap-anywhere">{setting.key}</span>}
        {description !== undefined && <p className="text-muted-foreground">{description}</p>}
      </div>
      <div className="flex min-w-0 flex-col items-start gap-1">
        {(setting.unreadableReason ?? null) === null && <span className="max-w-full truncate" title={summaryOf(labels, setting)}>{summaryOf(labels, setting)}</span>}
        <span className="flex flex-wrap gap-1">
          <Badge variant={setting.source === "Default" ? "outline" : "secondary"}>{labels.t(`settings.badge.${setting.source}`)}</Badge>
          <Badges setting={setting}/>
        </span>
      </div>
    </li>
  )
}

// What is typed shows at once, and the address follows, so that a link and the way back from a setting keep the search. An
// address that the page itself asked for says nothing new; any other, such as the navigation's, replaces the text.
function useSearchText(search: string | undefined, onSearch: (search: string | undefined) => void) {
  const [text, setText] = useState(search ?? "")
  const asked = useRef<string[]>([])
  useEffect(() => {
    const at = asked.current.lastIndexOf(search ?? "")
    if (at < 0) setText(search ?? "")
    else asked.current.splice(0, at + 1)
  }, [search])
  const type = (next: string) => {
    setText(next)
    asked.current.push(next)
    onSearch(next === "" ? undefined : next)
  }
  return [text, type] as const
}
