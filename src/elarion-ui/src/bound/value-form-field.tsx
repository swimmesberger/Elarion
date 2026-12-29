// The controls for a value whose type the page learns when it runs (`ValueField`): one field for a single value, a group of
// fields for a record. Inside a `CommandForm` whose form has `valueFieldSchema` as its schema and `valueToSend` in its
// `toParams`. Values are the form's, so a message of the server at `value.port` stands at the member `port`.
import {useEffect, useState, type ReactNode} from "react"
import {
  instantToWallTime, parseTimeSpan, valueLimits, wallTimeToInstant, type Labels, type ValueField, type ValueShape,
} from "@swimmesberger/elarion-ui-headless"
import {useLabels, type FieldBinding} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"
import {Input, Select, SelectContent, SelectItem, SelectTrigger, SelectValue, Textarea} from "../primitives/form-controls.js"
import {SegmentedControl} from "../primitives/segmented-control.js"
import {FormField, NumberField, SecretField, TextField, useFormHandle, type FieldControl, type FormFieldProps} from "./command-form.js"
import {DateField} from "./picker-fields.js"

/** The props of {@link ValueFormField}. */
export interface ValueFormFieldProps extends Omit<FormFieldProps, "children"> {
  readonly field: ValueField
  /** The value is a secret: a text is hidden while it is typed. */
  readonly secret?: boolean
  /**
   * Where the application's own words are, such as `settings.mail:smtp`: `<prefix>.<member>.label` and `.description` for a
   * record's member, `<prefix>.choice.<name>` for a choice. Without them a member shows its name and its declared description.
   */
  readonly labelPrefix?: string
}

/** The form field, or the fields of a record, for a value described by a `ValueField`. */
export function ValueFormField({field, name, label, description, labelPrefix, secret, className}: ValueFormFieldProps) {
  const labels = useLabels()
  const own = (key: string) => labelPrefix !== undefined && labels.has(`${labelPrefix}.${key}`) ? labels.t(`${labelPrefix}.${key}`) : undefined
  if (field.kind !== "Record") {
    return <SingleField {...{field, name, label, description, labelPrefix, secret, className}}/>
  }
  return (
    <fieldset data-slot="value-record" className={cn("grid gap-4 rounded-lg border p-4", className)}>
      <legend className="px-1 text-sm font-medium">{labels.t(label)}</legend>
      {description !== undefined && <div className="text-sm text-muted-foreground">{description}</div>}
      {(field.members ?? []).map((member) => (
        <SingleField
          key={member.name}
          field={member}
          name={`${name}.${member.name}`}
          label={own(`${member.name}.label`) ?? member.name}
          description={own(`${member.name}.description`) ?? member.description ?? undefined}
          labelPrefix={labelPrefix === undefined ? undefined : `${labelPrefix}.${member.name}`}
          secret={secret}
        />
      ))}
    </fieldset>
  )
}

type SingleFieldProps = Omit<ValueFormFieldProps, "field"> & { readonly field: ValueShape }

/** How many characters a text may have to get a control of one line. */
const ONE_LINE = 255

function SingleField({field, secret, labelPrefix, description, ...given}: SingleFieldProps) {
  const labels = useLabels()
  const props = {...given, description: hint(field, description, labels)}
  switch (field.kind) {
    case "Integer":
    case "Decimal":
      return <NumberField {...props} step={field.kind === "Integer" ? 1 : undefined} min={numberOf(field.minimum)} max={numberOf(field.maximum)}/>
    case "Boolean":
      return <ChoiceField {...props} choices={[true, false].map((value) => ({value, text: labels.t(value ? "elarion.value.yes" : "elarion.value.no")}))} segments/>
    case "Choice":
      return (
        <ChoiceField {...props} choices={(field.choices ?? []).map(({value, name}) => {
          const key = `${labelPrefix}.choice.${name}`
          return {value, text: labelPrefix !== undefined && labels.has(key) ? labels.t(key) : name}
        })}/>
      )
    case "Date":
      return <DateField {...props} min={field.minimum ?? undefined} max={field.maximum ?? undefined}/>
    case "Time":
      return (
        <FormField {...props}>
          {(binding, control) => (
            <Input
              {...withoutRequired(control)} type="time" step={1} className="w-fit" value={textOf(binding.value)} onBlur={binding.onBlur}
              // A browser leaves the seconds out where they are zero; the server wants them.
              onChange={({target: {value}}) => binding.onChange(value === "" ? undefined : value.length === 5 ? `${value}:00` : value)}
            />
          )}
        </FormField>
      )
    case "DateTime":
      return (
        <FormField {...props}>
          {(binding, control) => (
            <Input
              {...withoutRequired(control)} type="datetime-local" step={1} className="w-fit" onBlur={binding.onBlur}
              value={typeof binding.value === "string" ? instantToWallTime(binding.value, labels.timeZone) : ""}
              onChange={({target: {value}}) => binding.onChange(wallTimeToInstant(value, labels.timeZone))}
            />
          )}
        </FormField>
      )
    case "Duration":
      return <ParsedField {...props} parse={parseTimeSpan} format={String} invalid="elarion.value.duration.invalid"/>
    case "Record":
    case "Json":
      return <ParsedField {...props} parse={parseJson} format={formatJson} invalid="elarion.value.json.invalid" code/>
    case "Text":
      if (secret === true) return <SecretField {...props} autoComplete="off"/>
      return (field.maxLength ?? Number.POSITIVE_INFINITY) <= ONE_LINE
        ? <TextField {...props} autoComplete="off"/>
        // A text without a short limit may have several lines, which an input would drop. It grows from one.
        : (
          <FormField {...props}>
            {(binding, control) => (
              <Textarea
                {...withoutRequired(control)} rows={1} className="min-h-9" value={textOf(binding.value)} onBlur={binding.onBlur}
                onChange={({target: {value}}) => binding.onChange(value === "" && !binding.required ? undefined : value)}
              />
            )}
          </FormField>
        )
  }
}

// What the declaration says about the value, then its limits and how to write it.
function hint(field: ValueShape, description: ReactNode, labels: Labels): ReactNode {
  const format = field.kind === "Duration" ? "elarion.value.duration" : field.kind === "Json" || field.kind === "Record" ? "elarion.value.json" : undefined
  const rules = [valueLimits(field, labels), format === undefined ? undefined : labels.t(format)].filter((part) => part !== undefined).join(" ")
  if (rules === "") return description
  return description === undefined || description === null ? rules : <>{description} {rules}</>
}

interface FieldChoice {
  readonly value: unknown
  readonly text: string
}

const NONE = "none"

// A choice is known by its place: a value may be a number or a text, and a select holds texts.
function ChoiceField({choices, segments = false, ...props}: Omit<FormFieldProps, "children"> & {
  readonly choices: readonly FieldChoice[]
  readonly segments?: boolean
}) {
  const labels = useLabels()
  return (
    <FormField {...props}>
      {(binding, control) => {
        const empty = binding.value === undefined || binding.value === null
        const index = choices.findIndex(({value}) => JSON.stringify(value) === JSON.stringify(binding.value))
        const options = [
          ...(binding.required ? [] : [{value: NONE, label: labels.t("elarion.value.unset")}]),
          ...choices.map(({text}, at) => ({value: String(at), label: text})),
        ]
        const current = index >= 0 ? String(index) : empty && !binding.required ? NONE : undefined
        const pick = (value: string) => {
          binding.onChange(value === NONE ? undefined : choices[Number(value)]?.value)
          binding.onBlur()
        }
        const {name, ...wiring} = withoutRequired(control)
        if (segments) return <SegmentedControl {...wiring} options={options} value={current} onValueChange={pick}/>
        return (
          <Select name={name} value={current ?? ""} onValueChange={pick}>
            <SelectTrigger {...wiring} className="w-full"><SelectValue placeholder={labels.t("elarion.combobox.placeholder")}/></SelectTrigger>
            <SelectContent>
              {options.map((option) => <SelectItem key={option.value} value={option.value}>{option.label}</SelectItem>)}
            </SelectContent>
          </Select>
        )
      }}
    </FormField>
  )
}

interface ParsedProps {
  /** Reads the text; `undefined` when it is no value. */
  readonly parse: (text: string) => unknown
  readonly format: (value: unknown) => string
  /** The label of the message for a text that is no value. */
  readonly invalid: string
  readonly code?: boolean
}

// A value that is typed as text and held as what the text means. A text that means nothing puts a message on the field, which
// keeps the form from sending, and the form holds no value for it.
function ParsedField({parse, format, invalid, code, ...props}: Omit<FormFieldProps, "children"> & ParsedProps) {
  return <FormField {...props}>{(binding, control) => <ParsedControl {...{binding, control, parse, format, invalid, code}}/>}</FormField>
}

function ParsedControl({binding, control, parse, format, invalid, code = false}: ParsedProps & {
  readonly binding: FieldBinding
  readonly control: FieldControl
}) {
  const labels = useLabels()
  const {form, messagesBelow} = useFormHandle()
  const shown = (value: unknown) => value === undefined || value === null ? "" : format(value)
  const [text, setText] = useState(() => shown(binding.value))
  // A value set from outside shows; what the person is typing stays.
  const held = JSON.stringify(binding.value)
  useEffect(() => {
    setText((current) => held === undefined || JSON.stringify(parse(current)) === held ? current : shown(JSON.parse(held)))
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [held])

  const type = (next: string) => {
    setText(next)
    const value = next.trim() === "" ? undefined : parse(next)
    form.setIssue(binding.name, next.trim() !== "" && value === undefined ? labels.t(invalid) : undefined)
    binding.onChange(value)
  }
  const wiring = {...withoutRequired(control), value: text, onBlur: binding.onBlur, autoComplete: "off", spellCheck: false}
  if (!code) return <Input {...wiring} type="text" onChange={(event) => type(event.target.value)}/>
  // The field shows the message at its own path; one for a part of the value names the part.
  const parts = Object.entries(messagesBelow(binding.name))
  return (
    <>
      <Textarea {...wiring} className="font-mono text-xs" onChange={(event) => type(event.target.value)}/>
      {parts.length > 0 && (
        <ul role="alert" className="text-sm text-destructive">
          {parts.map(([path, messages]) => (
            <li key={path}><span className="font-mono text-xs">{path.slice(binding.name.length).replace(/^\./, "")}</span> {messages.join(" ")}</li>
          ))}
        </ul>
      )}
    </>
  )
}

function parseJson(text: string): unknown {
  try {
    return JSON.parse(text)
  } catch {
    return undefined
  }
}

function formatJson(value: unknown): string {
  return JSON.stringify(value, null, 2)
}

// The form validates; `required` on the control would add the browser's own message.
function withoutRequired({required: _required, ...control}: FieldControl) {
  return control
}

function textOf(value: unknown): string {
  return value === undefined || value === null ? "" : String(value)
}

function numberOf(limit: string | null | undefined): number | undefined {
  return limit === undefined || limit === null ? undefined : Number(limit)
}
