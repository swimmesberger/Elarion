// The surface a picker opens in: a popover beside its field, or on a phone a sheet at the bottom of the screen
// (spec 0045, FR-014). The width that separates the two is Tailwind's `sm` breakpoint.
import {createContext, useContext, useSyncExternalStore, type ComponentProps, type ReactNode} from "react"
import {cn} from "../lib/cn.js"
import {Popover, PopoverContent, PopoverTrigger} from "./overlays.js"
import {Sheet, SheetContent, SheetHeader, SheetTitle, SheetTrigger} from "./sheet.js"

/** Where a picker opens. */
export type PickerSurface = "popover" | "sheet"

const WIDE = "(min-width: 40rem)"

function subscribe(onChange: () => void): () => void {
  if (typeof window === "undefined" || typeof window.matchMedia !== "function") return () => {}
  const query = window.matchMedia(WIDE)
  query.addEventListener("change", onChange)
  return () => query.removeEventListener("change", onChange)
}

function surfaceNow(): PickerSurface {
  if (typeof window === "undefined" || typeof window.matchMedia !== "function") return "popover"
  return window.matchMedia(WIDE).matches ? "popover" : "sheet"
}

/** The surface a picker opens in at the current viewport width: a sheet below Tailwind's `sm`, a popover above. */
export function usePickerSurface(): PickerSurface {
  return useSyncExternalStore(subscribe, surfaceNow, () => "popover")
}

const SurfaceContext = createContext<PickerSurface>("popover")

/** A picker's root: a popover or a sheet, by the viewport's width. */
export function Picker({open, onOpenChange, children}: {
  readonly open?: boolean
  readonly onOpenChange?: (open: boolean) => void
  readonly children?: ReactNode
}) {
  const surface = usePickerSurface()
  const Root = surface === "sheet" ? Sheet : Popover
  return (
    <SurfaceContext.Provider value={surface}>
      <Root open={open} onOpenChange={onOpenChange}>{children}</Root>
    </SurfaceContext.Provider>
  )
}

/** What opens the picker; renders its child (`asChild`) like a Radix trigger. */
export function PickerTrigger(props: ComponentProps<typeof PopoverTrigger>) {
  const surface = useContext(SurfaceContext)
  return surface === "sheet" ? <SheetTrigger {...props}/> : <PopoverTrigger {...props}/>
}

/** The picker's panel. `title` names it: the sheet shows it, the popover gives it to assistive technology. */
export function PickerContent({title, className, children, onOpenAutoFocus}: {
  readonly title: string
  readonly className?: string
  readonly children?: ReactNode
  readonly onOpenAutoFocus?: (event: Event) => void
}) {
  const surface = useContext(SurfaceContext)
  if (surface === "sheet") {
    return (
      <SheetContent side="bottom" data-surface="sheet" aria-describedby={undefined} onOpenAutoFocus={onOpenAutoFocus} className={cn("gap-0", className)}>
        <SheetHeader className="pb-0">
          <SheetTitle>{title}</SheetTitle>
        </SheetHeader>
        <div className="overflow-y-auto p-4 pt-2">{children}</div>
      </SheetContent>
    )
  }
  return (
    <PopoverContent align="start" role="dialog" aria-label={title} data-surface="popover" onOpenAutoFocus={onOpenAutoFocus} className={cn("w-auto p-0", className)}>
      {children}
    </PopoverContent>
  )
}
