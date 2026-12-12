// Calendar: one month as a grid of days to pick from, in the shell's locale (spec 0045, FR-009). Its weeks start on
// the locale's first day; the keyboard moves by day (arrows left and right), week (up and down), month (Page Up and
// Page Down) and to the week's ends (Home, End), and Enter picks. No date library: the month's layout and the names
// come from the headless package over Intl.
import {useEffect, useMemo, useRef, useState, type KeyboardEvent} from "react"
import {ChevronLeftIcon, ChevronRightIcon} from "lucide-react"
import {addDays, addMonths, calendarMonth, monthTitle, todayIso, weekdayNames, weekdayOf, weekStart} from "@swimmesberger/elarion-ui-headless"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"
import {buttonVariants} from "./button.js"

/** The props of {@link Calendar}. */
export interface CalendarProps {
  /** The picked day, ISO text (`2026-12-31`). */
  readonly value?: string | undefined
  /** Called with the day the person picks. */
  readonly onSelect?: (date: string) => void
  /** The earliest day that can be picked, ISO text. */
  readonly min?: string | undefined
  /** The latest day that can be picked, ISO text. */
  readonly max?: string | undefined
  /** The day to show and focus first when there is no value; today when omitted. */
  readonly defaultDate?: string | undefined
  /** Moves the focus into the grid when the calendar mounts. */
  readonly autoFocus?: boolean
  readonly className?: string
}

/** A month of days to pick one from. */
export function Calendar({value, onSelect, min, max, defaultDate, autoFocus = false, className}: CalendarProps) {
  const labels = useLabels()
  const locale = labels.locale
  const firstDay = useMemo(() => weekStart(locale), [locale])
  const today = todayIso()
  const clamp = (date: string) => (min !== undefined && date < min ? min : max !== undefined && date > max ? max : date)
  const [focused, setFocused] = useState(() => clamp(value ?? defaultDate ?? today))
  const month = focused.slice(0, 7)
  const weeks = useMemo(() => calendarMonth(`${month}-01`, firstDay), [month, firstDay])
  const shortNames = useMemo(() => weekdayNames(locale, firstDay, "short"), [locale, firstDay])
  const longNames = useMemo(() => weekdayNames(locale, firstDay, "long"), [locale, firstDay])
  const title = monthTitle(focused, locale)
  const grid = useRef<HTMLTableElement>(null)
  const moveFocus = useRef(autoFocus)

  useEffect(() => {
    if (!moveFocus.current) return
    grid.current?.querySelector<HTMLButtonElement>(`button[data-date="${focused}"]`)?.focus()
  }, [focused])

  const disabled = (date: string) => (min !== undefined && date < min) || (max !== undefined && date > max)
  const go = (date: string, focus: boolean) => {
    moveFocus.current = focus
    setFocused(clamp(date))
  }

  const onKeyDown = (event: KeyboardEvent<HTMLTableElement>) => {
    const intoWeek = (weekdayOf(focused) - firstDay + 7) % 7
    const target = ({
      ArrowLeft: () => addDays(focused, -1),
      ArrowRight: () => addDays(focused, 1),
      ArrowUp: () => addDays(focused, -7),
      ArrowDown: () => addDays(focused, 7),
      PageUp: () => addMonths(focused, -1),
      PageDown: () => addMonths(focused, 1),
      Home: () => addDays(focused, -intoWeek),
      End: () => addDays(focused, 6 - intoWeek),
    } as Record<string, (() => string) | undefined>)[event.key]
    if (target === undefined) return
    event.preventDefault()
    go(target(), true)
  }

  const navButton = cn(buttonVariants({variant: "ghost", size: "icon"}), "size-8")
  return (
    <div data-slot="calendar" className={cn("w-fit p-3", className)}>
      <div className="flex items-center justify-between gap-2 pb-2">
        <button
          type="button"
          className={navButton}
          aria-label={labels.t("elarion.calendar.previous-month")}
          disabled={min !== undefined && `${addMonths(`${month}-01`, -1).slice(0, 7)}-31` < min}
          onClick={() => go(addMonths(focused, -1), false)}
        >
          <ChevronLeftIcon aria-hidden/>
        </button>
        <div className="text-sm font-medium" aria-live="polite">{title}</div>
        <button
          type="button"
          className={navButton}
          aria-label={labels.t("elarion.calendar.next-month")}
          disabled={max !== undefined && `${addMonths(`${month}-01`, 1).slice(0, 7)}-01` > max}
          onClick={() => go(addMonths(focused, 1), false)}
        >
          <ChevronRightIcon aria-hidden/>
        </button>
      </div>
      <table ref={grid} role="grid" aria-label={title} className="border-collapse" onKeyDown={onKeyDown}>
        <thead>
          <tr>
            {shortNames.map((name, index) => (
              <th key={longNames[index]} scope="col" abbr={longNames[index]} className="size-9 text-xs font-normal text-muted-foreground">
                {name}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {weeks.map((week) => (
            <tr key={week[0]!.date}>
              {week.map((day) => {
                const selected = day.date === value
                return (
                  <td key={day.date} role="gridcell" aria-selected={selected} className="p-0 text-center">
                    <button
                      type="button"
                      data-date={day.date}
                      tabIndex={day.date === focused ? 0 : -1}
                      disabled={disabled(day.date)}
                      aria-label={labels.formatDate(day.date, {dateStyle: "full"})}
                      aria-current={day.date === today ? "date" : undefined}
                      onClick={() => {
                        go(day.date, true)
                        onSelect?.(day.date)
                      }}
                      className={cn(
                        buttonVariants({variant: selected ? "default" : "ghost", size: "icon"}),
                        "size-9 font-normal",
                        !day.inMonth && !selected && "text-muted-foreground",
                        day.date === today && !selected && "bg-accent text-accent-foreground"
                      )}
                    >
                      {day.day}
                    </button>
                  </td>
                )
              })}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  )
}
