// The application's one search field: it asks the search provider of every module (`shellSearchProviders`) and leads to what
// they found. The Clients module finds clients by parts of what they are known by, Invoicing its invoices by their number,
// the Jobs page a job by its id or key, the audit trail the trace id an error message shows, the Settings page a setting by
// its name.
import {useState} from "react"
import {Input} from "@swimmesberger/elarion-ui"
import {searchTarget, ShellLink, useLabels, useShellSearch} from "@swimmesberger/elarion-ui-headless/react"

export function ShellSearch() {
  const [text, setText] = useState("")
  const labels = useLabels()
  const {groups, isSearching} = useShellSearch(text)
  return (
    <div role="search" className="mb-4 px-3">
      <Input type="search" aria-label="Search" placeholder="Search clients, invoices, settings, an id" value={text} onChange={(event) => setText(event.target.value)}/>
      {text.trim() !== "" && (
        <div aria-live="polite" className="mt-2 flex flex-col gap-2 text-sm">
          {groups.map((group) => (
            <section key={group.id} aria-label={labels.t(group.label)}>
              <p className="text-xs text-muted-foreground">{labels.t(group.label)}</p>
              {group.error !== undefined && <p>Could not be asked.</p>}
              {group.hits.map((hit) => (
                <ShellLink key={hit.id} {...searchTarget(hit)} className="block truncate underline-offset-4 hover:underline">
                  {hit.title}{hit.description !== undefined && <span className="text-muted-foreground"> {hit.description}</span>}
                </ShellLink>
              ))}
            </section>
          ))}
          {!isSearching && groups.length === 0 && <p className="text-muted-foreground">Nothing found.</p>}
        </div>
      )}
    </div>
  )
}
