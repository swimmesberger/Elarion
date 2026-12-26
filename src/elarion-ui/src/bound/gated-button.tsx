// A button that stays in its place when the caller may not use it, and says why (spec 0115). A UX projection: the server
// authorizes every call.
import {useId, useState, type ComponentProps} from "react"
import type {CallDecision} from "@swimmesberger/elarion-contributions"
import {refusalText} from "@swimmesberger/elarion-ui-headless"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"
import {Button, buttonVariants} from "../primitives/button.js"
import {Tooltip, TooltipContent, TooltipTrigger} from "../primitives/overlays.js"

/** The props of {@link GatedButton}, and a button's; without `asChild`, since a link that looks closed is still followed. */
export interface GatedButtonProps extends Omit<ComponentProps<typeof Button>, "asChild"> {
  /** Whether the caller may do it: a command's `allowed`, or `useCanCall(client, method)`. */
  readonly gate?: CallDecision
  /** Why it is not possible now, though the caller may do it: a label key, or the text itself. */
  readonly refusal?: string
}

/** A button that explains itself while it is closed. */
export function GatedButton({gate, refusal, ...props}: GatedButtonProps) {
  const labels = useLabels()
  const reason = (gate === undefined ? undefined : refusalText(labels, gate)) ?? (refusal === undefined ? undefined : labels.t(refusal))
  return reason === undefined ? <Button {...props}/> : <ClosedButton reason={reason} {...props}/>
}

type ClosedButtonProps = Omit<GatedButtonProps, "gate" | "refusal"> & { readonly reason: string }

// `aria-disabled` and not `disabled`: a disabled button gets neither the pointer nor the focus, so it could tell nobody.
// Radix closes a tooltip when its trigger is pressed, which is how a finger asks, so the button says when it is open.
function ClosedButton({reason, variant, size, className, disabled: _disabled, onClick: _onClick, type: _type, ...props}: ClosedButtonProps) {
  const [open, setOpen] = useState(false)
  const reasonId = useId()
  const show = () => setOpen(true)
  const hide = () => setOpen(false)
  // It looks the same under the pointer: what lights up looks usable.
  const look = cn(buttonVariants({variant, size}), className).split(" ").filter((name) => !name.includes("hover:")).join(" ")
  return (
    <>
      <Tooltip open={open} disableHoverableContent>
        <TooltipTrigger asChild>
          <button
            data-slot="button"
            {...props}
            type="button"
            aria-disabled="true"
            aria-describedby={reasonId}
            className={cn(look, "cursor-not-allowed opacity-50")}
            onClick={show}
            onFocus={show}
            onBlur={hide}
            onPointerEnter={(event) => {
              if (event.pointerType !== "touch") show()
            }}
            onPointerLeave={(event) => {
              if (event.pointerType !== "touch") hide()
            }}
          />
        </TooltipTrigger>
        <TooltipContent className="max-w-xs" onEscapeKeyDown={hide} onPointerDownOutside={hide}>{reason}</TooltipContent>
      </Tooltip>
      <span id={reasonId} hidden>{reason}</span>
    </>
  )
}
