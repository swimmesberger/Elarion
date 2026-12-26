// The shell's notifications, on Radix's toast (spec 0115). They live in a store beside React's state, so a notification
// does not render the tree of the shell again.
import {useState, useSyncExternalStore, type ReactNode} from "react"
import {Toast as ToastPrimitive} from "radix-ui"
import {XIcon} from "lucide-react"
import {useLabels, type ShellNotification} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"
import {Alert, type AlertProps} from "../primitives/alert.js"
import {Button} from "../primitives/button.js"

const MOST_SHOWN = 3
const DURATION = 5_000
// An error asks for something, so it takes longer to read.
const ERROR_DURATION = 12_000

const VARIANTS: Readonly<Record<ShellNotification["kind"], AlertProps["variant"]>> = {
  success: "success",
  error: "destructive",
  info: "default",
  warning: "warning",
}

interface Toast extends ShellNotification {
  readonly id: number
}

function createToasts() {
  let toasts: readonly Toast[] = []
  let nextId = 1
  const listeners = new Set<() => void>()
  const set = (next: readonly Toast[]) => {
    toasts = next
    for (const listener of [...listeners]) listener()
  }
  const isSame = (one: ShellNotification, other: ShellNotification) =>
    one.kind === other.kind && one.title === other.title && one.description === other.description
  return {
    subscribe(listener: () => void) {
      listeners.add(listener)
      return () => void listeners.delete(listener)
    },
    snapshot: () => toasts,
    notify: (notification: ShellNotification) =>
      set([...toasts.filter((toast) => !isSame(toast, notification)), {...notification, id: nextId++}].slice(-MOST_SHOWN)),
    dismiss: (id: number) => set(toasts.filter((toast) => toast.id !== id)),
  }
}

/** Options of {@link useToaster}. */
export interface ToasterOptions {
  /** Classes of the list, to place it: at the top on a phone, at the bottom right otherwise. */
  readonly className?: string
}

/**
 * The shell's notifications: pass `notify` to the shell and render `toaster` in its `ShellProvider`. An error stays longer
 * than the others, and the time stands still while somebody points at one or has the focus in it.
 */
export function useToaster({className}: ToasterOptions = {}): {
  readonly notify: (notification: ShellNotification) => void
  readonly toaster: ReactNode
} {
  const [toasts] = useState(createToasts)
  return {notify: toasts.notify, toaster: <Toaster toasts={toasts} className={className}/>}
}

function Toaster({toasts, className}: { readonly toasts: ReturnType<typeof createToasts>; readonly className: string | undefined }) {
  const labels = useLabels()
  const shown = useSyncExternalStore(toasts.subscribe, toasts.snapshot, toasts.snapshot)
  return (
    <ToastPrimitive.Provider label={labels.t("elarion.toast.label")}>
      {shown.map(({id, kind, title, description}) => (
        <ToastPrimitive.Root
          key={id}
          data-slot="toast"
          type={kind === "error" ? "foreground" : "background"}
          duration={kind === "error" ? ERROR_DURATION : DURATION}
          onOpenChange={(open) => {
            if (!open) toasts.dismiss(id)
          }}
          className="pointer-events-auto w-full rounded-lg bg-popover shadow-lg outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50 data-[swipe=cancel]:translate-x-0 data-[swipe=cancel]:transition-transform data-[swipe=end]:hidden data-[swipe=move]:translate-x-(--radix-toast-swipe-move-x)"
        >
          <Alert
            variant={VARIANTS[kind]}
            title={title}
            action={
              <ToastPrimitive.Close asChild>
                <Button variant="ghost" size="icon-sm" className="-my-1 -mr-1.5">
                  <XIcon aria-hidden/>
                  <span className="sr-only">{labels.t("elarion.action.dismiss")}</span>
                </Button>
              </ToastPrimitive.Close>
            }
          >
            {description !== undefined && <p className="text-muted-foreground">{description}</p>}
          </Alert>
        </ToastPrimitive.Root>
      ))}
      <ToastPrimitive.Viewport
        label={labels.t("elarion.toast.region", {hotkey: "{hotkey}"})}
        className={cn(
          "pointer-events-none fixed inset-x-4 top-[calc(env(safe-area-inset-top)+1rem)] z-[100] flex flex-col gap-2 outline-none sm:top-auto sm:right-4 sm:bottom-4 sm:left-auto sm:w-96",
          className
        )}
      />
    </ToastPrimitive.Provider>
  )
}
