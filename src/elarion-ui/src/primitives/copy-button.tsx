// A button that copies a text and says whether it worked (spec 0112).
import {useEffect, useState, type ComponentProps, type MouseEvent} from "react"
import {CheckIcon, CopyIcon, XIcon} from "lucide-react"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"
import {copyText} from "../lib/clipboard.js"
import {Button} from "./button.js"

const ICONS = {idle: CopyIcon, copied: CheckIcon, failed: XIcon}

/** How long the button shows the outcome; a failure longer, because its tooltip says what to do instead. */
const SHOWN_FOR = {copied: 1_600, failed: 4_000}

/** The props of {@link CopyButton}: its own, and a button's. */
export interface CopyButtonProps extends Omit<ComponentProps<typeof Button>, "asChild" | "children" | "onClick" | "type"> {
  /** The text to copy. */
  readonly text: string
  /** Names what is copied, as it reads after "Copy": a label key, or the text itself ("the digest"). */
  readonly what: string
  /** A visible text beside the icon, which is then the button's name: a label key, or the text itself. */
  readonly label?: string
  /** Called with whether the text was copied, for a notification of the application's own. */
  readonly onCopied?: (copied: boolean) => void
}

/**
 * Copies `text`, shows for a moment whether it worked and tells a screen reader. `data-state` is `idle`, `copied` or
 * `failed`. It works in a dialog and on a page without `https` too, as {@link copyText} does.
 */
export function CopyButton({text, what, label, onCopied, variant = "ghost", size, className, ...props}: CopyButtonProps) {
  const labels = useLabels()
  const [state, setState] = useState<"idle" | "copied" | "failed">("idle")

  useEffect(() => {
    if (state === "idle") return
    const timer = setTimeout(() => setState("idle"), SHOWN_FOR[state])
    return () => clearTimeout(timer)
  }, [state])

  async function copy(event: MouseEvent<HTMLButtonElement>) {
    const near = event.currentTarget.parentElement
    // Back to idle first, so that copying again is said and shown again.
    setState("idle")
    const copied = await copyText(text, near)
    setState(copied ? "copied" : "failed")
    onCopied?.(copied)
  }

  const Icon = ICONS[state]
  const name = labels.t("elarion.copy.action", {what: labels.t(what)})
  const failed = labels.t("elarion.copy.failed")
  return (
    <>
      <Button
        variant={variant}
        size={size ?? (label === undefined ? "icon-sm" : "sm")}
        data-slot="copy-button"
        data-state={state}
        title={state === "failed" ? failed : name}
        aria-label={label === undefined ? name : undefined}
        className={cn(
          label === undefined && "text-muted-foreground",
          "data-[state=copied]:text-foreground data-[state=failed]:text-destructive",
          className
        )}
        onClick={(event) => void copy(event)}
        {...props}
      >
        <Icon aria-hidden/>
        {label !== undefined && labels.t(label)}
      </Button>
      {/* Beside the button: assistive technology ignores a live region inside one. */}
      <span role="status" className="sr-only">
        {state === "copied" ? labels.t("elarion.copy.copied") : state === "failed" ? failed : ""}
      </span>
    </>
  )
}
