// A labelled field with its description and its error: the one layout and ARIA wiring of `Field`, which needs no form,
// and of the command form's `FormField` (spec 0112).
import {useId, type ComponentProps, type ReactNode} from "react"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"
import {Label} from "../primitives/form-controls.js"

/** What a field's control takes: spread it on an `Input`, a `SelectTrigger`, a `SegmentedControl` or any other. */
export interface FieldControlProps {
  readonly id: string
  /** The label's id: a label's `for` names an input, but no group. */
  readonly "aria-labelledby": string
  /** The ids of the description and the error, when they show. */
  readonly "aria-describedby": string | undefined
  readonly "aria-invalid": boolean
  readonly "aria-required": boolean
}

interface FieldLayoutProps extends Omit<ComponentProps<"div">, "children"> {
  readonly label: string
  readonly description: ReactNode
  readonly error: string | undefined
  readonly invalid: boolean
  readonly required: boolean
  /** Whether a screen reader hears the error when it appears. */
  readonly announceError: boolean
  readonly children: (control: FieldControlProps) => ReactNode
}

/** The layout `Field` and `FormField` share. */
export function FieldLayout({label, description, error, invalid, required, announceError, className, children, ...props}: FieldLayoutProps) {
  const labels = useLabels()
  const id = useId()
  const labelId = `${id}-label`
  const messageId = `${id}-message`
  const descriptionId = `${id}-description`
  const describedBy = [description !== undefined ? descriptionId : undefined, error !== undefined ? messageId : undefined]
    .filter((part) => part !== undefined)
    .join(" ")
  return (
    <div data-invalid={invalid || undefined} className={cn("grid gap-2", className)} {...props}>
      <Label id={labelId} htmlFor={id} className={invalid ? "text-destructive" : undefined}>
        {labels.t(label)}
        {required && (
          <span className="text-destructive" title={labels.t("elarion.form.required")} aria-hidden>*</span>
        )}
      </Label>
      {children({
        id,
        "aria-labelledby": labelId,
        "aria-describedby": describedBy === "" ? undefined : describedBy,
        "aria-invalid": invalid,
        "aria-required": required,
      })}
      {description !== undefined && <div id={descriptionId} className="text-sm text-muted-foreground">{description}</div>}
      {error !== undefined && (
        <p id={messageId} role={announceError ? "alert" : undefined} className="text-sm text-destructive">{error}</p>
      )}
    </div>
  )
}

/** The props of {@link Field}. */
export interface FieldProps {
  /** A label key, or the text itself. */
  readonly label: string
  /** What helps to fill the field; it stays while an error shows. */
  readonly description?: ReactNode
  /** What is wrong with the value: a label key, or the text itself. */
  readonly error?: string
  /** Marks the field as required; the page checks it. */
  readonly required?: boolean
  /** Renders the control with the props that wire it to the label, the description and the error. */
  readonly children: (control: FieldControlProps) => ReactNode
  readonly className?: string
}

/** A labelled field without a command form; in a `CommandForm`, `FormField` and the fields over it know the member. */
export function Field({error, description, required = false, ...props}: FieldProps) {
  const labels = useLabels()
  return (
    <FieldLayout
      data-slot="field"
      description={description}
      error={error === undefined ? undefined : labels.t(error)}
      invalid={error !== undefined}
      required={required}
      announceError
      {...props}
    />
  )
}
