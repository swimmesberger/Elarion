// Sheet: a panel at an edge of the screen, shadcn/ui's component API on Radix Dialog. Radix traps the focus, closes on
// Escape and on a press outside, and returns the focus to the trigger (spec 0045, FR-015). The pickers open in a
// bottom sheet on a phone.
import type {ComponentProps} from "react"
import {Dialog as SheetPrimitive} from "radix-ui"
import {XIcon} from "lucide-react"
import {cva, type VariantProps} from "class-variance-authority"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"

export const Sheet = SheetPrimitive.Root
export const SheetTrigger = SheetPrimitive.Trigger
export const SheetClose = SheetPrimitive.Close
export const SheetPortal = SheetPrimitive.Portal

export function SheetOverlay({className, ...props}: ComponentProps<typeof SheetPrimitive.Overlay>) {
  return <SheetPrimitive.Overlay data-slot="sheet-overlay" className={cn("fixed inset-0 z-50 bg-black/50", className)} {...props}/>
}

// Each side keeps its content clear of the device's safe-area insets on the edges it touches.
export const sheetVariants = cva("fixed z-50 flex flex-col gap-4 bg-background shadow-lg outline-hidden", {
  variants: {
    side: {
      top: "inset-x-0 top-0 max-h-[85dvh] border-b pt-[env(safe-area-inset-top)]",
      right: "inset-y-0 right-0 h-full w-3/4 border-l pr-[env(safe-area-inset-right)] sm:max-w-sm",
      bottom: "inset-x-0 bottom-0 max-h-[85dvh] rounded-t-lg border-t pb-[env(safe-area-inset-bottom)]",
      left: "inset-y-0 left-0 h-full w-3/4 border-r pl-[env(safe-area-inset-left)] sm:max-w-sm",
    },
  },
  defaultVariants: {side: "right"},
})

/** The sheet's panel, at the edge `side` names; `showCloseButton` adds the close button its label service names. */
export function SheetContent({className, children, side = "right", showCloseButton = true, ...props}:
  ComponentProps<typeof SheetPrimitive.Content> & VariantProps<typeof sheetVariants> & { readonly showCloseButton?: boolean }) {
  const labels = useLabels()
  return (
    <SheetPortal>
      <SheetOverlay/>
      <SheetPrimitive.Content data-slot="sheet-content" data-side={side} className={cn(sheetVariants({side}), className)} {...props}>
        {children}
        {showCloseButton && (
          <SheetPrimitive.Close
            data-slot="sheet-close"
            className="absolute top-4 right-4 rounded-xs opacity-70 transition-opacity hover:opacity-100 focus:ring-2 focus:ring-ring focus:ring-offset-2 focus:outline-hidden disabled:pointer-events-none [&_svg]:pointer-events-none [&_svg]:shrink-0 [&_svg:not([class*='size-'])]:size-4"
          >
            <XIcon aria-hidden/>
            <span className="sr-only">{labels.t("elarion.action.close")}</span>
          </SheetPrimitive.Close>
        )}
      </SheetPrimitive.Content>
    </SheetPortal>
  )
}

export function SheetHeader({className, ...props}: ComponentProps<"div">) {
  return <div data-slot="sheet-header" className={cn("flex flex-col gap-1.5 p-4", className)} {...props}/>
}

export function SheetFooter({className, ...props}: ComponentProps<"div">) {
  return <div data-slot="sheet-footer" className={cn("mt-auto flex flex-col gap-2 p-4", className)} {...props}/>
}

export function SheetTitle({className, ...props}: ComponentProps<typeof SheetPrimitive.Title>) {
  return <SheetPrimitive.Title data-slot="sheet-title" className={cn("font-semibold text-foreground", className)} {...props}/>
}

export function SheetDescription({className, ...props}: ComponentProps<typeof SheetPrimitive.Description>) {
  return <SheetPrimitive.Description data-slot="sheet-description" className={cn("text-sm text-muted-foreground", className)} {...props}/>
}
