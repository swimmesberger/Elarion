// Columns of the data table. A column is sortable when its sort key is one of the list method's sort keys, so a
// column never offers a sort the server refuses.
import type {ReactNode} from "react"
import type {Labels} from "@swimmesberger/elarion-ui-headless"
import {RelativeTime} from "./relative-time.js"

/** What a cell renders with. */
export interface CellContext {
  readonly labels: Labels
}

/** One column of a data table. */
export interface Column<Row> {
  readonly id: string
  /** The header: a label key, or the text itself. */
  readonly header: string
  readonly cell: (row: Row, context: CellContext) => ReactNode
  /** The sort key this column sorts by; the column's id when omitted. */
  readonly sortKey?: string
  readonly align?: "left" | "right" | "center"
  /** Classes of the column's cells; the header keeps the table's. */
  readonly className?: string
}

/** Options every column kind takes. */
export interface ColumnOptions {
  /** The header: a label key, or the text itself. */
  readonly label: string
  readonly sortKey?: string
  readonly align?: Column<unknown>["align"]
  /** Classes of the column's cells (`font-mono`); the header keeps the table's. */
  readonly className?: string
}

type KeyOf<Row> = keyof Row & string

/** Builds columns from a row's members. */
export interface ColumnBuilder<Row> {
  /** The member as text. */
  text(key: KeyOf<Row>, options: ColumnOptions): Column<Row>
  /** The member as a number in the shell's locale. */
  number(key: KeyOf<Row>, options: ColumnOptions & { readonly format?: Intl.NumberFormatOptions }): Column<Row>
  /** The member as money; `currency` is a code or reads it from the row, `minorUnits` for an amount in cents. */
  money(key: KeyOf<Row>, options: ColumnOptions & {
    readonly currency: string | ((row: Row) => string)
    readonly minorUnits?: boolean
  }): Column<Row>
  /** The member as a calendar date. */
  date(key: KeyOf<Row>, options: ColumnOptions): Column<Row>
  /** The member as a date and time. */
  dateTime(key: KeyOf<Row>, options: ColumnOptions): Column<Row>
  /** The member as the time since or until then, with the exact time beside it unless `exact` is false. */
  relativeTime(key: KeyOf<Row>, options: ColumnOptions & { readonly exact?: boolean }): Column<Row>
  /** Anything else. */
  custom(id: string, options: ColumnOptions & { readonly cell: (row: Row, context: CellContext) => ReactNode }): Column<Row>
}

function base<Row>(id: string, options: ColumnOptions, cell: Column<Row>["cell"]): Column<Row> {
  return {
    id,
    header: options.label,
    cell,
    sortKey: options.sortKey,
    align: options.align,
    className: options.className,
  }
}

function read(row: unknown, key: string): unknown {
  return (row as Record<string, unknown>)[key]
}

const builder: ColumnBuilder<never> = {
  text: (key, options) => base(key, options, (row) => {
    const value = read(row, key)
    return value === null || value === undefined ? "" : String(value)
  }),
  number: (key, options) => base(key, {...options, align: options.align ?? "right"}, (row, {labels}) => {
    const value = read(row, key)
    return typeof value === "number" ? labels.formatNumber(value, options.format) : ""
  }),
  money: (key, options) => base(key, {...options, align: options.align ?? "right"}, (row, {labels}) => {
    const value = read(row, key)
    if (typeof value !== "number") return ""
    const currency = typeof options.currency === "function" ? options.currency(row) : options.currency
    return labels.formatMoney(value, currency, {fromMinorUnits: options.minorUnits === true})
  }),
  date: (key, options) => base(key, options, (row, {labels}) => {
    const value = read(row, key)
    return typeof value === "string" || typeof value === "number" ? labels.formatDate(value) : ""
  }),
  dateTime: (key, options) => base(key, options, (row, {labels}) => {
    const value = read(row, key)
    return typeof value === "string" || typeof value === "number" ? labels.formatDateTime(value) : ""
  }),
  relativeTime: (key, options) => base(key, options, (row) => {
    const value = read(row, key)
    return typeof value === "string" || typeof value === "number" ? <RelativeTime value={value} exact={options.exact}/> : ""
  }),
  custom: (id, options) => base(id, options, options.cell),
}

/** Defines a table's columns: `defineColumns<InvoiceRow>((c) => [c.text("number", { label: "Number" })])`. */
export function defineColumns<Row>(build: (columns: ColumnBuilder<Row>) => readonly Column<Row>[]): readonly Column<Row>[] {
  return build(builder as unknown as ColumnBuilder<Row>)
}
