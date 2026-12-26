// One of a few choices, side by side (spec 0112): radio buttons, which bring the group, the arrow keys and the one tab
// stop, drawn as segments.
import {useId, type ComponentProps, type ReactNode} from "react"
import {cn} from "../lib/cn.js"

/** One choice of a {@link SegmentedControl}. */
export interface SegmentedOption<T extends string> {
  readonly value: T
  readonly label: ReactNode
}

/** The props of {@link SegmentedControl}; name it with `aria-label` or `aria-labelledby`. */
export interface SegmentedControlProps<T extends string> extends Omit<ComponentProps<"div">, "children" | "defaultValue" | "onChange" | "role"> {
  readonly options: readonly SegmentedOption<T>[]
  /** The current choice; `null` or `undefined` when nothing is chosen yet. */
  readonly value: NoInfer<T> | null | undefined
  readonly onValueChange: (value: T) => void
  readonly disabled?: boolean
}

/** Picks one of a few choices that are all visible; for many choices use a `Select`, for the parts of a page `Tabs`. */
export function SegmentedControl<T extends string>({options, value, onValueChange, disabled, className, ...props}: SegmentedControlProps<T>) {
  const name = useId()
  return (
    <div
      role="radiogroup"
      data-slot="segmented-control"
      aria-disabled={disabled || undefined}
      className={cn(
        "inline-flex w-fit max-w-full flex-wrap gap-0.5 rounded-lg border border-transparent bg-muted p-[3px] text-muted-foreground aria-invalid:border-destructive",
        className
      )}
      {...props}
    >
      {options.map((option) => (
        <label
          key={option.value}
          data-slot="segmented-control-option"
          className="relative inline-flex min-h-7 min-w-0 grow cursor-pointer items-center justify-center gap-1.5 rounded-md border border-transparent px-2.5 py-1 text-center text-sm font-medium transition-[color,box-shadow] select-none hover:text-foreground has-checked:bg-background has-checked:text-foreground has-checked:shadow-sm has-focus-visible:border-ring has-focus-visible:ring-[3px] has-focus-visible:ring-ring/50 has-disabled:pointer-events-none has-disabled:opacity-50 dark:has-checked:border-input dark:has-checked:bg-input/30 [&_svg]:pointer-events-none [&_svg]:shrink-0 [&_svg:not([class*='size-'])]:size-4"
        >
          <input
            type="radio"
            name={name}
            value={option.value}
            checked={option.value === value}
            disabled={disabled}
            onChange={() => onValueChange(option.value)}
            className="sr-only"
          />
          {option.label}
        </label>
      ))}
    </div>
  )
}
