// The data table over a list (useList): server paging, sorting from the method's sort keys, preset chips, row
// actions gated by canCall, selection, and empty, loading and error states. The list queries again on the client
// events it names; the table only renders its state.
import {useState, type ReactNode} from "react"
import {ArrowDownIcon, ArrowUpDownIcon, ArrowUpIcon, ChevronLeftIcon, ChevronRightIcon, EllipsisIcon} from "lucide-react"
import {ShellLink, useShell, type ConfirmRequest, type ListHandle, type ShellIcon} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"
import {Button} from "../primitives/button.js"
import {Checkbox, Select, SelectContent, SelectItem, SelectTrigger, SelectValue} from "../primitives/form-controls.js"
import {DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger} from "../primitives/overlays.js"
import {Skeleton, Table, TableBody, TableCell, TableHead, TableHeader, TableRow} from "../primitives/display.js"
import type {Column} from "./columns.js"
import {EmptyState, ErrorState} from "./states.js"

/** An action on a row. Gated by `method`'s requirements when it names one; hidden when the caller may not call it. */
export interface RowAction<Row> {
  readonly id: string
  /** A label key, or the text itself. */
  readonly label: string
  readonly icon?: ShellIcon
  /** The method the action calls; its requirements gate the action. */
  readonly method?: string
  /** The params of that call, for a member-scoped permission. */
  readonly params?: (row: Row) => unknown
  /** Where the action goes; through the shell's navigation. */
  readonly to?: (row: Row) => string
  readonly onSelect?: (row: Row) => void
  /** Ask before the action runs. */
  readonly confirm?: ConfirmRequest | ((row: Row) => ConfirmRequest)
  readonly destructive?: boolean
}

/** The props of {@link DataTable}. */
export interface DataTableProps<Row> {
  readonly list: ListHandle<Row>
  readonly columns: readonly Column<Row>[]
  readonly rowActions?: readonly RowAction<Row>[]
  /** How row actions show: a menu per row, or a button each. Defaults to a menu. */
  readonly actionsAs?: "menu" | "buttons"
  /** Where a row leads; its first cell becomes a link through the shell's navigation. */
  readonly rowLink?: (row: Row) => string
  /** Rows can be selected; the selection is the list's. */
  readonly selectable?: boolean
  /** The table's accessible name. */
  readonly label?: string
  /** A preset's text; `{method}.preset.{name}` from the labels when omitted. */
  readonly presetLabel?: (name: string) => string
  /** What an empty list shows. */
  readonly empty?: ReactNode
  readonly className?: string
}

/** A table over a list method. */
export function DataTable<Row>({
  list,
  columns,
  rowActions = [],
  actionsAs = "menu",
  rowLink,
  selectable = false,
  label,
  presetLabel,
  empty,
  className,
}: DataTableProps<Row>) {
  const shell = useShell()
  const {labels} = shell
  const [running, setRunning] = useState(false)
  const rows = list.page.rows
  const actionsFor = (row: Row) =>
    rowActions.filter((action) => action.method === undefined || list.canCall(action.method, action.params?.(row)).allowed)
  const showActions = rowActions.length > 0 && rows.some((row) => actionsFor(row).length > 0)
  const columnCount = columns.length + (selectable ? 1 : 0) + (showActions ? 1 : 0)
  const allSelected = rows.length > 0 && rows.every((row) => list.selection.has(list.rowKey(row)))
  const someSelected = !allSelected && rows.some((row) => list.selection.has(list.rowKey(row)))

  async function run(action: RowAction<Row>, row: Row) {
    if (action.confirm !== undefined) {
      const request = typeof action.confirm === "function" ? action.confirm(row) : action.confirm
      setRunning(true)
      try {
        if (!(await shell.confirm(request))) return
      } finally {
        setRunning(false)
      }
    }
    if (action.to !== undefined) shell.navigation.navigate(action.to(row))
    action.onSelect?.(row)
  }

  return (
    <div data-slot="data-table" className={cn("flex flex-col gap-3", className)}>
      {list.presets.length > 0 && (
        <PresetChips list={list} presetLabel={presetLabel}/>
      )}
      {list.error !== undefined && list.page.rows.length === 0 ? (
        <ErrorState error={list.error} onRetry={list.refetch}/>
      ) : (
        <Table aria-label={label} aria-busy={list.isFetching}>
          <TableHeader>
            <TableRow>
              {selectable && (
                <TableHead className="w-0">
                  <Checkbox
                    aria-label={labels.t("elarion.list.select-all")}
                    checked={allSelected ? true : someSelected ? "indeterminate" : false}
                    onCheckedChange={(checked) => list.setAllSelected(checked === true)}
                    disabled={rows.length === 0}
                  />
                </TableHead>
              )}
              {columns.map((column) => (
                <HeaderCell key={column.id} list={list} column={column}/>
              ))}
              {showActions && (
                <TableHead className="w-0">
                  <span className="sr-only">{labels.t("elarion.action.actions")}</span>
                </TableHead>
              )}
            </TableRow>
          </TableHeader>
          <TableBody>
            {list.isPending ? (
              Array.from({length: 3}, (_, index) => (
                <TableRow key={`loading-${index}`} aria-hidden>
                  <TableCell colSpan={columnCount}>
                    <Skeleton className="h-5 w-full"/>
                  </TableCell>
                </TableRow>
              ))
            ) : rows.length === 0 ? (
              <TableRow>
                <TableCell colSpan={columnCount} className="p-0">
                  {empty ?? <EmptyState className="border-0"/>}
                </TableCell>
              </TableRow>
            ) : (
              rows.map((row) => {
                const key = list.rowKey(row)
                const selected = list.selection.has(key)
                const actions = actionsFor(row)
                return (
                  <TableRow key={key} data-state={selected ? "selected" : undefined}>
                    {selectable && (
                      <TableCell>
                        <Checkbox
                          aria-label={labels.t("elarion.list.select-row")}
                          checked={selected}
                          onCheckedChange={() => list.toggleSelected(key)}
                        />
                      </TableCell>
                    )}
                    {columns.map((column, index) => {
                      const content = column.cell(row, {labels})
                      return (
                        <TableCell key={column.id} className={cn(alignClass(column.align), column.className)}>
                          {index === 0 && rowLink !== undefined ? (
                            <ShellLink to={rowLink(row)} className="font-medium underline-offset-4 hover:underline">{content}</ShellLink>
                          ) : content}
                        </TableCell>
                      )
                    })}
                    {showActions && (
                      <TableCell className="text-right">
                        {actions.length > 0 && (
                          actionsAs === "buttons" ? (
                            <div className="flex justify-end gap-1">
                              {actions.map((action) => {
                                const Icon = action.icon
                                const text = labels.t(action.label)
                                return (
                                  <Button
                                    key={action.id}
                                    variant="ghost"
                                    size={Icon === undefined ? "sm" : "icon-sm"}
                                    title={text}
                                    disabled={running}
                                    className={action.destructive ? "text-destructive" : undefined}
                                    onClick={() => void run(action, row)}
                                  >
                                    {Icon === undefined ? text : (
                                      <>
                                        <Icon aria-hidden/>
                                        <span className="sr-only">{text}</span>
                                      </>
                                    )}
                                  </Button>
                                )
                              })}
                            </div>
                          ) : (
                            <DropdownMenu>
                              <DropdownMenuTrigger asChild>
                                <Button variant="ghost" size="icon-sm" disabled={running}>
                                  <EllipsisIcon aria-hidden/>
                                  <span className="sr-only">{labels.t("elarion.action.actions")}</span>
                                </Button>
                              </DropdownMenuTrigger>
                              <DropdownMenuContent align="end">
                                {actions.map((action) => {
                                  const Icon = action.icon
                                  return (
                                    <DropdownMenuItem
                                      key={action.id}
                                      variant={action.destructive ? "destructive" : "default"}
                                      onSelect={() => void run(action, row)}
                                    >
                                      {Icon !== undefined && <Icon aria-hidden/>}
                                      {labels.t(action.label)}
                                    </DropdownMenuItem>
                                  )
                                })}
                              </DropdownMenuContent>
                            </DropdownMenu>
                          )
                        )}
                      </TableCell>
                    )}
                  </TableRow>
                )
              })
            )}
          </TableBody>
        </Table>
      )}
      {list.error !== undefined && list.page.rows.length > 0 && (
        <ErrorState error={list.error} onRetry={list.refetch} className="p-4"/>
      )}
      <Pager list={list} selectable={selectable}/>
    </div>
  )
}

function alignClass(align: Column<unknown>["align"]): string | undefined {
  return align === "right" ? "text-right" : align === "center" ? "text-center" : undefined
}

function HeaderCell<Row>({list, column}: { readonly list: ListHandle<Row>; readonly column: Column<Row> }) {
  const {labels} = useShell()
  const header = labels.t(column.header)
  const sortKey = column.sortKey ?? column.id
  if (!list.isSortable(sortKey)) {
    return <TableHead className={alignClass(column.align)}>{header}</TableHead>
  }
  const direction = list.sortDirection(sortKey)
  const Icon = direction === "ascending" ? ArrowUpIcon : direction === "descending" ? ArrowDownIcon : ArrowUpDownIcon
  return (
    <TableHead
      aria-sort={direction ?? "none"}
      className={alignClass(column.align)}
    >
      <Button
        variant="ghost"
        size="sm"
        className="-ml-3"
        aria-label={labels.t("elarion.list.sort-by", {column: header})}
        onClick={(event) => list.toggleSort(sortKey, event.shiftKey)}
      >
        {header}
        <Icon className={direction === undefined ? "opacity-50" : undefined} aria-hidden/>
      </Button>
    </TableHead>
  )
}

/** The chips of a list method's presets: one per preset and "all". */
export function PresetChips<Row>({list, presetLabel}: {
  readonly list: ListHandle<Row>
  readonly presetLabel?: (name: string) => string
}) {
  const {labels} = useShell()
  const text = (name: string) => {
    if (presetLabel !== undefined) return presetLabel(name)
    const key = `${list.method}.preset.${name}`
    return labels.has(key) ? labels.t(key) : name
  }
  return (
    <div role="group" aria-label={labels.t("elarion.list.presets")} className="flex flex-wrap gap-2">
      {[undefined, ...list.presets].map((name) => {
        const active = list.state.preset === name
        return (
          <Button
            key={name ?? ""}
            size="sm"
            variant={active ? "secondary" : "outline"}
            aria-pressed={active}
            className="rounded-full"
            onClick={() => list.applyPreset(name)}
          >
            {name === undefined ? labels.t("elarion.list.preset-all") : text(name)}
          </Button>
        )
      })}
    </div>
  )
}

/** Paging controls: previous and next, the page and its count, the page size. Nothing for a list that does not page. */
export function Pager<Row>({list, selectable = false}: { readonly list: ListHandle<Row>; readonly selectable?: boolean }) {
  const {labels} = useShell()
  const {page, state, config} = list
  if (config.paging === "none") {
    return selectable && list.selection.size > 0
      ? <p className="text-sm text-muted-foreground">{labels.t("elarion.list.selected", {count: list.selection.size})}</p>
      : null
  }
  const position = config.paging === "offset"
    ? page.pageCount !== undefined
      ? labels.t("elarion.pager.page-of", {page: state.page, pages: page.pageCount})
      : labels.t("elarion.pager.page", {page: state.page})
    : undefined
  return (
    <nav aria-label={labels.t("elarion.pager.label")} className="flex flex-wrap items-center justify-between gap-3 text-sm">
      <div className="text-muted-foreground">
        {selectable && list.selection.size > 0
          ? labels.t("elarion.list.selected", {count: list.selection.size})
          : page.total !== undefined ? labels.t("elarion.pager.total", {total: page.total}) : null}
      </div>
      <div className="flex items-center gap-3">
        <div className="flex items-center gap-2">
          <span className="text-muted-foreground" id={`${list.method}-size-label`}>{labels.t("elarion.pager.size")}</span>
          <Select value={String(state.size)} onValueChange={(value) => list.setSize(Number(value))}>
            <SelectTrigger size="sm" aria-labelledby={`${list.method}-size-label`}>
              <SelectValue/>
            </SelectTrigger>
            <SelectContent>
              {list.sizeOptions.map((size) => (
                <SelectItem key={size} value={String(size)}>{size}</SelectItem>
              ))}
            </SelectContent>
          </Select>
        </div>
        {position !== undefined && <span aria-live="polite">{position}</span>}
        <div className="flex gap-1">
          <Button variant="outline" size="icon-sm" onClick={list.previous} disabled={!page.hasPrevious || list.isFetching}>
            <ChevronLeftIcon aria-hidden/>
            <span className="sr-only">{labels.t("elarion.pager.previous")}</span>
          </Button>
          <Button variant="outline" size="icon-sm" onClick={list.next} disabled={!page.hasNext || list.isFetching}>
            <ChevronRightIcon aria-hidden/>
            <span className="sr-only">{labels.t("elarion.pager.next")}</span>
          </Button>
        </div>
      </div>
    </nav>
  )
}
