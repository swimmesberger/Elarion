// Combobox: a picker with a search input over a listbox of options (spec 0045, FR-006). The input follows the WAI-ARIA
// combobox pattern: the arrow keys, Home and End move the active option, Enter picks it, Escape closes the picker
// without a change. The options are found in the list's markup, so they may come from any source.
import {
  createContext,
  useCallback,
  useContext,
  useId,
  useLayoutEffect,
  useRef,
  useState,
  type ComponentProps,
  type KeyboardEvent,
  type ReactNode,
  type RefObject,
} from "react"
import {cn} from "../lib/cn.js"
import {Picker, PickerContent, PickerTrigger} from "./picker.js"

interface ComboboxContextValue {
  readonly listId: string
  readonly listRef: RefObject<HTMLUListElement | null>
  readonly activeId: string | undefined
  setActiveId(id: string | undefined): void
  readonly value: string | undefined
  select(value: string): void
}

const ComboboxContext = createContext<ComboboxContextValue | null>(null)

function useCombobox(): ComboboxContextValue {
  const context = useContext(ComboboxContext)
  if (context === null) throw new Error("A combobox part must be inside a <Combobox>.")
  return context
}

/** The props of {@link Combobox}. */
export interface ComboboxProps {
  /** The picked option's value. */
  readonly value?: string | undefined
  /** Called with the option the person picks; the picker closes. */
  readonly onValueChange?: (value: string) => void
  readonly open?: boolean
  readonly onOpenChange?: (open: boolean) => void
  readonly children?: ReactNode
}

/** A combobox's root: its picked value, whether it is open, and the picker it opens. */
export function Combobox({value, onValueChange, open: openProp, onOpenChange, children}: ComboboxProps) {
  const listId = useId()
  const listRef = useRef<HTMLUListElement>(null)
  const [activeId, setActiveId] = useState<string | undefined>()
  const [openState, setOpenState] = useState(false)
  const open = openProp ?? openState
  const setOpen = useCallback((next: boolean) => {
    setOpenState(next)
    onOpenChange?.(next)
    if (!next) setActiveId(undefined)
  }, [onOpenChange])
  const select = useCallback((picked: string) => {
    onValueChange?.(picked)
    setOpen(false)
  }, [onValueChange, setOpen])
  return (
    <ComboboxContext.Provider value={{listId, listRef, activeId, setActiveId, value, select}}>
      <Picker open={open} onOpenChange={setOpen}>{children}</Picker>
    </ComboboxContext.Provider>
  )
}

/** The button that shows the picked option and opens the picker. */
export function ComboboxTrigger({className, children, ...props}: ComponentProps<"button">) {
  return (
    <PickerTrigger asChild>
      <button
        type="button"
        data-slot="combobox-trigger"
        aria-haspopup="listbox"
        className={cn(
          "flex h-9 w-full items-center justify-between gap-2 rounded-md border border-input bg-transparent px-3 py-2 text-left text-sm whitespace-nowrap shadow-xs transition-[color,box-shadow] outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 disabled:cursor-not-allowed disabled:opacity-50 aria-invalid:border-destructive aria-invalid:ring-destructive/20 data-[placeholder]:text-muted-foreground dark:bg-input/30 [&_svg]:pointer-events-none [&_svg]:shrink-0 [&_svg:not([class*='size-'])]:size-4",
          className
        )}
        {...props}
      >
        {children}
      </button>
    </PickerTrigger>
  )
}

/** The picker's panel, named by `title`. */
export function ComboboxContent({title, className, children}: {
  readonly title: string
  readonly className?: string
  readonly children?: ReactNode
}) {
  return <PickerContent title={title} className={cn("flex w-(--radix-popover-trigger-width) min-w-64 flex-col", className)}>{children}</PickerContent>
}

function options(list: HTMLUListElement | null): HTMLElement[] {
  return list === null ? [] : [...list.querySelectorAll<HTMLElement>('[role="option"]:not([aria-disabled="true"])')]
}

/** The search input; it moves the active option and picks it from the keyboard. */
export function ComboboxInput({className, onKeyDown, ...props}: ComponentProps<"input">) {
  const {listId, listRef, activeId, setActiveId} = useCombobox()
  const handleKeyDown = (event: KeyboardEvent<HTMLInputElement>) => {
    onKeyDown?.(event)
    if (event.defaultPrevented) return
    const all = options(listRef.current)
    const index = all.findIndex((option) => option.id === activeId)
    const move = (next: HTMLElement | undefined) => {
      if (next === undefined) return
      event.preventDefault()
      setActiveId(next.id)
      next.scrollIntoView?.({block: "nearest"})
    }
    if (event.key === "ArrowDown") move(all[Math.min(index + 1, all.length - 1)] ?? all[0])
    else if (event.key === "ArrowUp") move(all[Math.max(index - 1, 0)] ?? all[0])
    else if (event.key === "Home" && event.ctrlKey) move(all[0])
    else if (event.key === "End" && event.ctrlKey) move(all.at(-1))
    else if (event.key === "Enter") {
      event.preventDefault()
      all[index]?.click()
    }
  }
  return (
    <input
      type="text"
      role="combobox"
      aria-expanded="true"
      aria-controls={listId}
      aria-autocomplete="list"
      aria-activedescendant={activeId}
      autoComplete="off"
      data-slot="combobox-input"
      className={cn("h-9 w-full border-b bg-transparent px-3 text-sm outline-none placeholder:text-muted-foreground", className)}
      onKeyDown={handleKeyDown}
      {...props}
    />
  )
}

/** The listbox of options. */
export function ComboboxList({className, children, ...props}: ComponentProps<"ul">) {
  const {listId, listRef, activeId, setActiveId} = useCombobox()
  // When the options change (a new search), the active option stays if it is still there, else the picked option
  // or the first becomes active.
  useLayoutEffect(() => {
    const all = options(listRef.current)
    if (all.some((option) => option.id === activeId)) return
    const next = all.find((option) => option.getAttribute("aria-selected") === "true") ?? all[0]
    if (next?.id !== activeId) setActiveId(next?.id)
  })
  return (
    <ul ref={listRef} id={listId} role="listbox" data-slot="combobox-list" className={cn("max-h-72 overflow-y-auto p-1", className)} {...props}>
      {children}
    </ul>
  )
}

/** One option; `value` is what picking it sets. */
export function ComboboxItem({value, disabled = false, className, children}: {
  readonly value: string
  readonly disabled?: boolean
  readonly className?: string
  readonly children?: ReactNode
}) {
  const {activeId, setActiveId, value: picked, select} = useCombobox()
  const id = useId()
  const active = activeId === id
  return (
    <li
      id={id}
      role="option"
      aria-selected={picked === value}
      aria-disabled={disabled || undefined}
      data-active={active || undefined}
      data-value={value}
      className={cn(
        "relative flex cursor-default items-center gap-2 rounded-sm px-2 py-1.5 text-sm outline-hidden select-none data-[active]:bg-accent data-[active]:text-accent-foreground aria-disabled:pointer-events-none aria-disabled:opacity-50 aria-selected:font-medium",
        className
      )}
      onMouseMove={() => {
        if (!active && !disabled) setActiveId(id)
      }}
      onClick={() => {
        if (!disabled) select(value)
      }}
    >
      {children}
    </li>
  )
}

/** A line under the options: no match, more matches, loading. */
export function ComboboxMessage({className, ...props}: ComponentProps<"div">) {
  return <div role="status" data-slot="combobox-message" className={cn("px-3 py-2 text-sm text-muted-foreground", className)} {...props}/>
}
