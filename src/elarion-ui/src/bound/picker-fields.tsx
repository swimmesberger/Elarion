// The command form's picker fields (spec 0045): a combobox that searches a list method or filters fixed options, a
// date field in the shell's locale with a calendar, and a duration field that reads what people write. Each is a
// FormField: its label, description, required mark and message come from there; text a control cannot read puts a
// message on the field through the form's issues, which keeps the form from sending.
import {useEffect, useMemo, useState, type ReactNode} from "react"
import {CalendarIcon, CheckIcon, ChevronsUpDownIcon, XIcon} from "lucide-react"
import {
  durationKind,
  durationMinutes,
  durationValue,
  formatDuration,
  isIsoDate,
  parseDuration,
  parseLocalDate,
} from "@swimmesberger/elarion-ui-headless"
import {useLabels, useListSearch, type FieldBinding, type ListHandle} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"
import {buttonVariants} from "../primitives/button.js"
import {Calendar} from "../primitives/calendar.js"
import {Combobox, ComboboxContent, ComboboxInput, ComboboxItem, ComboboxList, ComboboxMessage, ComboboxTrigger} from "../primitives/combobox.js"
import {Input} from "../primitives/form-controls.js"
import {Picker, PickerContent, PickerTrigger} from "../primitives/picker.js"
import {FormField, useFormHandle, type FieldControl, type FormFieldProps, type SelectOption} from "./command-form.js"
import {ErrorState} from "./states.js"

type FieldProps = Omit<FormFieldProps, "children">

function textOf(label: ReactNode): string | undefined {
  return typeof label === "string" || typeof label === "number" ? String(label) : undefined
}

// Case and accents do not matter when fixed options are filtered.
function fold(text: string): string {
  return text.normalize("NFD").replace(/\p{Diacritic}/gu, "").toLocaleLowerCase()
}

/** The props of {@link ComboboxField} over a list method. */
export interface ListComboboxProps<Row> {
  /** The list to search, from `useList`. */
  readonly list: ListHandle<Row>
  /** The params member of the list method that takes the search text. */
  readonly search: string
  /** The option a row stands for. */
  readonly option: (row: Row) => SelectOption
  /** How long typing must pause before the list asks again, in milliseconds. */
  readonly delayMs?: number
  readonly options?: never
}

/** The props of {@link ComboboxField} over fixed options. */
export interface StaticComboboxProps {
  readonly options: readonly SelectOption[]
  readonly list?: never
  readonly search?: never
  readonly option?: never
}

/** The props of {@link ComboboxField}. */
export type ComboboxFieldProps<Row> = FieldProps & (ListComboboxProps<Row> | StaticComboboxProps) & {
  /** The option of the initial value, when it is not among the loaded options. */
  readonly selected?: SelectOption
  /** What the field shows without a value; Elarion's "Choose…" when omitted. */
  readonly placeholder?: string
}

/** A field that picks one record: it searches a list method as the person types, or filters fixed options. */
export function ComboboxField<Row>(props: ComboboxFieldProps<Row>) {
  return props.list !== undefined
    ? <ListCombobox {...(props as FieldProps & ListComboboxProps<Row> & { selected?: SelectOption; placeholder?: string })}/>
    : <StaticCombobox {...(props as FieldProps & StaticComboboxProps & { selected?: SelectOption; placeholder?: string })}/>
}

function ListCombobox<Row>({list, search, option, delayMs, selected, placeholder, ...field}: FieldProps & ListComboboxProps<Row> & {
  readonly selected?: SelectOption
  readonly placeholder?: string
}) {
  const labels = useLabels()
  const searchHandle = useListSearch(list, search, delayMs === undefined ? {} : {delayMs})
  const items = useMemo(() => list.page.rows.map(option), [list.page.rows, option])
  const loading = items.length === 0 && (list.isPending || searchHandle.isSearching)
  const footer = list.error !== undefined
    ? <ErrorState compact error={list.error} onRetry={list.refetch} className="m-1 w-auto"/>
    : loading
      ? <ComboboxMessage>{labels.t("elarion.list.loading")}</ComboboxMessage>
      : items.length === 0
        ? <ComboboxMessage>{labels.t("elarion.combobox.empty")}</ComboboxMessage>
        : searchHandle.hasMore
          ? <ComboboxMessage>{labels.t("elarion.combobox.more")}</ComboboxMessage>
          : null
  // The options only resemble the text then (a method that answers a SearchPage), and the person must know it to pick.
  const similar = list.page.similar && list.error === undefined && !searchHandle.isSearching
  return (
    <ComboboxFieldView
      {...field}
      header={similar ? <ComboboxMessage>{labels.t("elarion.combobox.similar", {search: searchHandle.text.trim()})}</ComboboxMessage> : null}
      items={list.error === undefined ? items : []}
      text={searchHandle.text}
      onTextChange={searchHandle.setText}
      footer={footer}
      selected={selected}
      placeholder={placeholder}
    />
  )
}

function StaticCombobox({options, selected, placeholder, ...field}: FieldProps & StaticComboboxProps & {
  readonly selected?: SelectOption
  readonly placeholder?: string
}) {
  const labels = useLabels()
  const [text, setText] = useState("")
  const items = useMemo(() => {
    const query = fold(text.trim())
    if (query === "") return options
    return options.filter((item) => fold(textOf(item.label) ?? item.value).includes(query))
  }, [options, text])
  const footer = items.length === 0 ? <ComboboxMessage>{labels.t("elarion.combobox.empty")}</ComboboxMessage> : null
  return <ComboboxFieldView {...field} items={items} text={text} onTextChange={setText} footer={footer} selected={selected} placeholder={placeholder}/>
}

function ComboboxFieldView({header, items, text, onTextChange, footer, selected, placeholder, ...props}: FieldProps & {
  readonly header?: ReactNode
  readonly items: readonly SelectOption[]
  readonly text: string
  readonly onTextChange: (text: string) => void
  readonly footer: ReactNode
  readonly selected: SelectOption | undefined
  readonly placeholder: string | undefined
}) {
  const labels = useLabels()
  // The option picked here keeps its label when a later search no longer lists it.
  const [picked, setPicked] = useState<SelectOption | undefined>()
  return (
    <FormField {...props}>
      {(field, control) => {
        // An empty string is no pick: forms often start a required member with "".
        const value = field.value === undefined || field.value === null || field.value === "" ? undefined : String(field.value)
        const current = value === undefined
          ? undefined
          : items.find((item) => item.value === value) ?? [picked, selected].find((item) => item?.value === value)
        return (
          <div className="flex items-center gap-1">
            <Combobox
              value={value}
              onValueChange={(next) => {
                setPicked(items.find((item) => item.value === next))
                field.onChange(next)
                field.onBlur()
              }}
              onOpenChange={(open) => {
                if (!open) field.onBlur()
              }}
            >
              <ComboboxTrigger
                id={control.id}
                name={control.name}
                aria-invalid={control["aria-invalid"]}
                aria-required={control["aria-required"]}
                aria-describedby={control["aria-describedby"]}
                data-placeholder={value === undefined ? "" : undefined}
              >
                <span className="truncate">{current?.label ?? value ?? placeholder ?? labels.t("elarion.combobox.placeholder")}</span>
                <ChevronsUpDownIcon className="opacity-50" aria-hidden/>
              </ComboboxTrigger>
              <ComboboxContent title={labels.t(props.label)}>
                <ComboboxInput
                  aria-label={labels.t("elarion.combobox.search")}
                  placeholder={labels.t("elarion.combobox.search")}
                  value={text}
                  onChange={(event) => onTextChange(event.target.value)}
                />
                {header}
                <ComboboxList aria-label={labels.t(props.label)}>
                  {items.map((item) => (
                    <ComboboxItem key={item.value} value={item.value}>
                      <CheckIcon className={cn("size-4", item.value === value ? "opacity-100" : "opacity-0")} aria-hidden/>
                      {item.label}
                    </ComboboxItem>
                  ))}
                </ComboboxList>
                {footer}
              </ComboboxContent>
            </Combobox>
            {!field.required && value !== undefined && (
              <button
                type="button"
                className={cn(buttonVariants({variant: "ghost", size: "icon"}), "size-9 shrink-0")}
                aria-label={labels.t("elarion.combobox.clear")}
                onClick={() => {
                  field.onChange(undefined)
                  field.onBlur()
                }}
              >
                <XIcon aria-hidden/>
              </button>
            )}
          </div>
        )
      }}
    </FormField>
  )
}

/** The props of {@link DateField}. */
export interface DateFieldProps extends FieldProps {
  /** The earliest date, ISO text. */
  readonly min?: string
  /** The latest date, ISO text. */
  readonly max?: string
  readonly placeholder?: string
}

/** A calendar date in the shell's locale: typed in the locale's numeric order or picked from a calendar. */
export function DateField({min, max, placeholder, ...props}: DateFieldProps) {
  return (
    <FormField {...props}>
      {(field, control) => <DateControl field={field} control={control} label={props.label} min={min} max={max} placeholder={placeholder}/>}
    </FormField>
  )
}

function DateControl({field, control, label, min, max, placeholder}: {
  readonly field: FieldBinding
  readonly control: FieldControl
  readonly label: string
  readonly min: string | undefined
  readonly max: string | undefined
  readonly placeholder: string | undefined
}) {
  const labels = useLabels()
  const form = useFormHandle().form
  const locale = labels.locale
  const display = (date: string) => labels.formatDate(date, {dateStyle: undefined, year: "numeric", month: "2-digit", day: "2-digit"})
  const value = typeof field.value === "string" && isIsoDate(field.value) ? field.value : undefined
  const [text, setText] = useState(() => (value === undefined ? "" : display(value)))
  const [open, setOpen] = useState(false)

  // A value set from outside (a reset, an initial value arriving) shows; text the person is fixing stays.
  useEffect(() => {
    const typed = parseLocalDate(text, locale)
    if (value !== undefined && typed !== value) setText(display(value))
    else if (value === undefined && typed !== undefined) setText("")
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [value])

  const problem = (date: string | undefined, typed: string): string | undefined => {
    if (typed.trim() === "") return undefined
    if (date === undefined) return labels.t("elarion.date.invalid", {example: display("2026-12-31")})
    if (min !== undefined && date < min) return labels.t("elarion.date.before-min", {min: labels.formatDate(min)})
    if (max !== undefined && date > max) return labels.t("elarion.date.after-max", {max: labels.formatDate(max)})
    return undefined
  }

  const commit = (typed: string) => {
    const date = parseLocalDate(typed, locale)
    const issue = problem(date, typed)
    form.setIssue(field.name, issue)
    if (issue === undefined && date !== undefined) {
      field.onChange(date)
      setText(display(date))
    } else {
      field.onChange(undefined)
    }
    field.onBlur()
  }

  const {required: _required, ...inputControl} = control
  return (
    <div className="relative">
      <Input
        {...inputControl}
        type="text"
        inputMode="numeric"
        autoComplete="off"
        placeholder={placeholder ?? display("2026-12-31")}
        value={text}
        className="pr-10"
        onChange={(event) => {
          setText(event.target.value)
          if (event.target.value.trim() === "") {
            form.setIssue(field.name, undefined)
            field.onChange(undefined)
          }
        }}
        onBlur={() => commit(text)}
        // Enter submits the form: the typed text is read first, so the form sends what the person sees.
        onKeyDown={(event) => {
          if (event.key === "Enter") commit(text)
        }}
      />
      <Picker open={open} onOpenChange={setOpen}>
        <PickerTrigger asChild>
          <button
            type="button"
            className={cn(buttonVariants({variant: "ghost", size: "icon"}), "absolute top-0 right-0 size-9")}
            aria-label={labels.t("elarion.date.pick")}
          >
            <CalendarIcon aria-hidden/>
          </button>
        </PickerTrigger>
        <PickerContent title={labels.t(label)} onOpenAutoFocus={(event) => event.preventDefault()}>
          <Calendar
            value={value}
            min={min}
            max={max}
            autoFocus
            onSelect={(date) => {
              form.setIssue(field.name, undefined)
              field.onChange(date)
              setText(display(date))
              setOpen(false)
              field.onBlur()
            }}
          />
        </PickerContent>
      </Picker>
    </div>
  )
}

/** The props of {@link DurationField}; `min` and `max` are whole minutes. */
export interface DurationFieldProps extends FieldProps {
  /** The shortest duration, in minutes; 0 when omitted, so a negative duration is refused. */
  readonly min?: number
  /** The longest duration, in minutes. */
  readonly max?: number
  /** What a number without a unit counts: hours (the default) or minutes. */
  readonly bare?: "hours" | "minutes"
  readonly placeholder?: string
}

/** A length of time, typed as people write it (`1:30`, `1.5`, `1h 30m`, `90m`) and shown as `h:mm`. */
export function DurationField({min, max, bare, placeholder, ...props}: DurationFieldProps) {
  return (
    <FormField {...props}>
      {(field, control) => <DurationControl field={field} control={control} min={min} max={max} bare={bare} placeholder={placeholder}/>}
    </FormField>
  )
}

function DurationControl({field, control, min = 0, max, bare, placeholder}: {
  readonly field: FieldBinding
  readonly control: FieldControl
  readonly min: number | undefined
  readonly max: number | undefined
  readonly bare: "hours" | "minutes" | undefined
  readonly placeholder: string | undefined
}) {
  const labels = useLabels()
  const form = useFormHandle().form
  const kind = useMemo(() => durationKind(form.schema, field.name), [form.schema, field.name])
  const minutes = durationMinutes(field.value)
  const [text, setText] = useState(() => (minutes === undefined ? "" : formatDuration(minutes)))
  const options = {locale: labels.locale, bare: bare ?? "hours"} as const

  useEffect(() => {
    const typed = parseDuration(text, options)
    if (minutes !== undefined && typed !== minutes) setText(formatDuration(minutes))
    else if (minutes === undefined && typed !== undefined) setText("")
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [minutes])

  const commit = () => {
    const parsed = parseDuration(text, options)
    const issue = text.trim() === ""
      ? undefined
      : parsed === undefined
        ? labels.t("elarion.duration.invalid")
        : parsed < min
          ? labels.t("elarion.duration.below-min", {min: formatDuration(min)})
          : max !== undefined && parsed > max
            ? labels.t("elarion.duration.above-max", {max: formatDuration(max)})
            : undefined
    form.setIssue(field.name, issue)
    if (issue === undefined && parsed !== undefined) {
      field.onChange(durationValue(parsed, kind))
      setText(formatDuration(parsed))
    } else {
      field.onChange(undefined)
    }
    field.onBlur()
  }

  const {required: _required, ...inputControl} = control
  return (
    <Input
      {...inputControl}
      type="text"
      autoComplete="off"
      placeholder={placeholder ?? "1:30"}
      value={text}
      onChange={(event) => {
        setText(event.target.value)
        if (event.target.value.trim() === "") {
          form.setIssue(field.name, undefined)
          field.onChange(undefined)
        }
      }}
      onBlur={commit}
      // Enter submits the form: the typed text is read first, so the form sends what the person sees.
      onKeyDown={(event) => {
        if (event.key === "Enter") commit()
      }}
    />
  )
}
