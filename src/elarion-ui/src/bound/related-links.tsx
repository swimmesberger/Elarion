// What else exists about a record, as the pages of all modules show it (ADR-0317).
import {RelatedLinks as HeadlessRelatedLinks, type RelatedLinksProps} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"

/**
 * The links modules contribute about a record, such as its audit entries and the jobs of its trace, in a row. Renders
 * nothing when there is none, so any detail page can place it: `<RelatedLinks resource="invoices" id={invoice.id}/>`.
 */
export function RelatedLinks({className, linkClassName, ...record}: RelatedLinksProps) {
  return (
    <HeadlessRelatedLinks
      {...record}
      className={cn("flex flex-wrap gap-x-4 gap-y-1 text-sm", className)}
      linkClassName={cn("inline-flex items-center gap-1.5 text-muted-foreground underline-offset-4 hover:text-foreground hover:underline", linkClassName)}
    />
  )
}
