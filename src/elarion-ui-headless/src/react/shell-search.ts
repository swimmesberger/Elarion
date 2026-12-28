// useShellSearch: the application's one search field over every module's provider (shellSearchProviders).
import {useEffect, useState} from "react"
import {useOptionalContributions} from "@swimmesberger/elarion-contributions/react"
import {shellSearchProviders, useShell, type SearchResult} from "./shell.js"

/** What one provider answered. */
export interface SearchGroup {
  /** The id of the provider's contribution. */
  readonly id: string
  /** The provider's label key. */
  readonly label: string
  readonly hits: readonly SearchResult[]
  /** Why the provider answered nothing, when it failed; the other providers' hits are there all the same. */
  readonly error?: unknown
}

/** What {@link useShellSearch} answers. */
export interface ShellSearch {
  /** The providers with a hit or an error, in their order. */
  readonly groups: readonly SearchGroup[]
  /** A provider has not answered for the current text yet. */
  readonly isSearching: boolean
}

/** Options of {@link useShellSearch}. */
export interface UseShellSearchOptions {
  /** How long typing must pause before the providers are asked, in milliseconds. Defaults to 250. */
  readonly delayMs?: number
}

const NOTHING: ShellSearch = {groups: [], isSearching: false}

/**
 * Asks every search provider the person may use for `text`, once typing pauses. A newer text ends the calls of the one
 * before. Render a hit as a link with its `to`, `module` and `params`.
 *
 * @example
 * ```tsx
 * const {groups} = useShellSearch(text)
 * groups.map((group) => group.hits.map((hit) => <ShellLink key={hit.id} {...searchTarget(hit)}>{hit.title}</ShellLink>))
 * ```
 */
export function useShellSearch(text: string, options: UseShellSearchOptions = {}): ShellSearch {
  const providers = useOptionalContributions(shellSearchProviders)
  const {transport, capabilities, labels} = useShell()
  const [state, setState] = useState<ShellSearch>(NOTHING)
  const delay = options.delayMs ?? 250
  const query = text.trim()

  useEffect(() => {
    if (query === "" || providers.length === 0) {
      setState(NOTHING)
      return
    }
    const abort = new AbortController()
    setState((previous) => ({...previous, isSearching: true}))
    const timer = setTimeout(() => {
      const answers = new Map<string, SearchGroup>()
      let open = providers.length
      const answered = (group: SearchGroup) => {
        if (abort.signal.aborted) return
        answers.set(group.id, group)
        open--
        setState({
          groups: providers.flatMap(({id}) => {
            const answer = answers.get(id)
            return answer === undefined || (answer.hits.length === 0 && answer.error === undefined) ? [] : [answer]
          }),
          isSearching: open > 0,
        })
      }
      for (const provider of providers) {
        const {id, label} = provider
        const context = {signal: abort.signal, transport, labels, can: (permission: string) => capabilities.hasPermission(permission)}
        // In a promise, so that a provider that throws is one that failed.
        Promise.resolve()
          .then(() => provider.search(query, context))
          .then((hits) => answered({id, label, hits}), (error: unknown) => answered({id, label, hits: [], error}))
      }
    }, delay)
    return () => {
      clearTimeout(timer)
      abort.abort()
    }
  }, [query, delay, providers, transport, capabilities, labels])

  return query === "" ? NOTHING : state
}

/** Where a hit leads, as a link takes it. */
export function searchTarget({to, module, params}: SearchResult): Pick<SearchResult, "to" | "module" | "params"> {
  return {to, module, params}
}
