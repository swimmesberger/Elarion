// The command form and its fields, over useCommandForm: client validation from the generated request schema, the
// server's validation messages on their fields, required marks from nullability, and the submit state.
import {createContext, useContext, useId, type ChangeEvent, type ComponentProps, type ReactNode} from "react"
import type {CommandFormHandle, FieldBinding} from "@swimmesberger/elarion-ui-headless/react"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"
import {Button} from "../primitives/button.js"
import {Input, Label, Select, SelectContent, SelectItem, SelectTrigger, SelectValue, Textarea} from "../primitives/form-controls.js"

const FormContext = createContext<CommandFormHandle<unknown> | null>(null)

/** The form a field is inside; a field outside a `CommandForm` throws. */
export function useFormHandle(): CommandFormHandle<unknown> {
  const form = useContext(FormContext)
  if (form === null) throw new Error("A form field must be inside a <CommandForm>.")
  return form
}

/** The props of {@link CommandForm}. */
export interface CommandFormProps<V> extends Omit<ComponentProps<"form">, "onSubmit"> {
  readonly form: CommandFormHandle<V>
  /** The submit button's text: a label key or the text itself. Elarion's "Save" when omitted. */
  readonly submitLabel?: string
  /** Buttons beside the submit button (a cancel). */
  readonly actions?: ReactNode
  /** False leaves the submit button out, for a form whose dialog renders its own. */
  readonly showSubmit?: boolean
}

/** A form that validates and sends a command. */
export function CommandForm<V>({form, submitLabel, actions, showSubmit = true, className, children, ...props}: CommandFormProps<V>) {
  const labels = useLabels()
  return (
    <FormContext.Provider value={form as CommandFormHandle<unknown>}>
      <form
        noValidate
        className={cn("flex flex-col gap-4", className)}
        onSubmit={(event) => void form.submit(event)}
        aria-busy={form.isSubmitting}
        {...props}
      >
        {children}
        <FormErrors/>
        {(showSubmit || actions !== undefined) && (
          <div className="flex flex-col-reverse gap-2 sm:flex-row sm:justify-end">
            {actions}
            {showSubmit && <SubmitButton label={submitLabel}/>}
          </div>
        )}
      </form>
    </FormContext.Provider>
  )
}

/** The form's submit button, disabled while the command runs. */
export function SubmitButton({label, className, ...props}: Omit<ComponentProps<typeof Button>, "type"> & { readonly label?: string }) {
  const form = useFormHandle()
  const labels = useLabels()
  return (
    <Button type="submit" disabled={form.isSubmitting} className={className} {...props}>
      {form.isSubmitting ? labels.t("elarion.action.submitting") : labels.t(label ?? "elarion.action.submit")}
    </Button>
  )
}

/** The messages that belong to no field. */
export function FormErrors({className}: { readonly className?: string }) {
  const form = useFormHandle()
  if (form.formErrors.length === 0) return null
  return (
    <div role="alert" className={cn("rounded-md border border-destructive/50 px-3 py-2 text-sm text-destructive", className)}>
      {form.formErrors.map((message) => <p key={message}>{message}</p>)}
    </div>
  )
}

/** What a field's control binds: ids and ARIA for the label, the message and requiredness. */
export interface FieldControl {
  readonly id: string
  readonly name: string
  readonly required: boolean
  readonly "aria-invalid": boolean
  readonly "aria-required": boolean
  readonly "aria-describedby": string | undefined
}

/** The props of {@link FormField}. */
export interface FormFieldProps {
  /** The member's path in the params (`email`, `address.street`). */
  readonly name: string
  /** A label key, or the text itself. */
  readonly label: string
  readonly description?: ReactNode
  /** Renders the control; it gets the field's state and the props that wire it to the label and its message. */
  readonly children: (field: FieldBinding, control: FieldControl) => ReactNode
  readonly className?: string
}

/** A labelled field with its message; the control is the child. */
export function FormField({name, label, description, children, className}: FormFieldProps) {
  const form = useFormHandle()
  const labels = useLabels()
  const id = useId()
  const field = form.field(name)
  const messageId = `${id}-message`
  const descriptionId = `${id}-description`
  const describedBy = [description !== undefined ? descriptionId : undefined, field.error !== undefined ? messageId : undefined]
    .filter((part) => part !== undefined)
    .join(" ")
  const control: FieldControl = {
    id,
    name,
    required: field.required,
    "aria-invalid": field.invalid,
    "aria-required": field.required,
    "aria-describedby": describedBy === "" ? undefined : describedBy,
  }
  return (
    <div data-slot="form-field" data-invalid={field.invalid || undefined} className={cn("grid gap-2", className)}>
      <Label htmlFor={id} className={field.invalid ? "text-destructive" : undefined}>
        {labels.t(label)}
        {field.required && (
          <span className="text-destructive" title={labels.t("elarion.form.required")} aria-hidden>*</span>
        )}
      </Label>
      {children(field, control)}
      {description !== undefined && <p id={descriptionId} className="text-sm text-muted-foreground">{description}</p>}
      {field.error !== undefined && <p id={messageId} className="text-sm text-destructive">{field.error}</p>}
    </div>
  )
}

function textOf(value: unknown): string {
  return value === undefined || value === null ? "" : String(value)
}

// A control with no value of its own is not required by the browser: the form validates, so `required` would only
// add the browser's own bubble.
function inputProps(field: FieldBinding, control: FieldControl) {
  const {required: _required, ...rest} = control
  return {...rest, onBlur: field.onBlur}
}

/** A text field. */
export function TextField({type = "text", placeholder, autoComplete, ...props}: Omit<FormFieldProps, "children"> & {
  readonly type?: "text" | "email" | "password" | "tel" | "url" | "search" | "date" | "datetime-local" | "time"
  readonly placeholder?: string
  readonly autoComplete?: string
}) {
  return (
    <FormField {...props}>
      {(field, control) => (
        <Input
          {...inputProps(field, control)}
          type={type}
          placeholder={placeholder}
          autoComplete={autoComplete}
          value={textOf(field.value)}
          // An emptied optional text is no value, which a nullable member takes; a required one stays "" so its
          // message says it is missing.
          onChange={(event: ChangeEvent<HTMLInputElement>) =>
            field.onChange(event.target.value === "" && !field.required ? undefined : event.target.value)}
        />
      )}
    </FormField>
  )
}

/** A multi-line text field. */
export function TextareaField({placeholder, ...props}: Omit<FormFieldProps, "children"> & { readonly placeholder?: string }) {
  return (
    <FormField {...props}>
      {(field, control) => (
        <Textarea
          {...inputProps(field, control)}
          placeholder={placeholder}
          value={textOf(field.value)}
          onChange={(event) => field.onChange(event.target.value === "" && !field.required ? undefined : event.target.value)}
        />
      )}
    </FormField>
  )
}

/** A number field; an empty field is no value. */
export function NumberField({step, min, max, placeholder, ...props}: Omit<FormFieldProps, "children"> & {
  readonly step?: number
  readonly min?: number
  readonly max?: number
  readonly placeholder?: string
}) {
  return (
    <FormField {...props}>
      {(field, control) => (
        <Input
          {...inputProps(field, control)}
          type="number"
          inputMode="decimal"
          step={step}
          min={min}
          max={max}
          placeholder={placeholder}
          value={textOf(field.value)}
          onChange={(event) => {
            const text = event.target.value
            field.onChange(text === "" || Number.isNaN(event.target.valueAsNumber) ? undefined : event.target.valueAsNumber)
          }}
        />
      )}
    </FormField>
  )
}

/** One option of a select field. */
export interface SelectOption {
  readonly value: string
  readonly label: ReactNode
}

/** A select field over fixed options. */
export function SelectField({options, placeholder, ...props}: Omit<FormFieldProps, "children"> & {
  readonly options: readonly SelectOption[]
  readonly placeholder?: string
}) {
  return (
    <FormField {...props}>
      {(field, control) => (
        <Select
          name={control.name}
          value={textOf(field.value)}
          onValueChange={(value) => {
            field.onChange(value)
            field.onBlur()
          }}
        >
          <SelectTrigger
            id={control.id}
            className="w-full"
            aria-invalid={control["aria-invalid"]}
            aria-required={control["aria-required"]}
            aria-describedby={control["aria-describedby"]}
          >
            <SelectValue placeholder={placeholder}/>
          </SelectTrigger>
          <SelectContent>
            {options.map((option) => (
              <SelectItem key={option.value} value={option.value}>{option.label}</SelectItem>
            ))}
          </SelectContent>
        </Select>
      )}
    </FormField>
  )
}
