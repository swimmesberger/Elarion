// A text nobody should read over somebody's shoulder: hidden until asked, and copied without being shown (spec 0115).
import {useState, type ComponentProps} from "react"
import {EyeIcon, EyeOffIcon} from "lucide-react"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"
import {Button} from "./button.js"
import {CopyButton} from "./copy-button.js"
import {Input} from "./form-controls.js"

/** The props of {@link SecretInput}, and an input's. */
export interface SecretInputProps extends Omit<ComponentProps<typeof Input>, "type" | "value" | "defaultValue"> {
  readonly value: string
  /** Offers to copy the value and names it ("the token"): a label key, or the text itself. */
  readonly copy?: string
}

/** An input for a secret; `readOnly` shows one that cannot be changed. */
export function SecretInput({value, copy, className, disabled, ...props}: SecretInputProps) {
  const labels = useLabels()
  const [shown, setShown] = useState(false)
  const Icon = shown ? EyeOffIcon : EyeIcon
  return (
    <div data-slot="secret-input" className="flex min-w-0 items-center gap-1">
      <Input
        autoComplete="off"
        autoCapitalize="off"
        spellCheck={false}
        {...props}
        type={shown ? "text" : "password"}
        value={value}
        disabled={disabled}
        className={cn("flex-1 font-mono", className)}
      />
      {/* The name stays while the state changes, or a screen reader would hear "hide, pressed". */}
      <Button variant="ghost" size="icon-sm" className="text-muted-foreground" aria-pressed={shown} disabled={disabled} onClick={() => setShown(!shown)}>
        <Icon aria-hidden/>
        <span className="sr-only">{labels.t("elarion.secret.show")}</span>
      </Button>
      {copy !== undefined && value !== "" && <CopyButton text={value} what={copy}/>}
    </div>
  )
}
