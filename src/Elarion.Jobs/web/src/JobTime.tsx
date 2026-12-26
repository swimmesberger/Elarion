// A time of a job, a queue or a schedule, or the page's sign for none.
import {RelativeTime} from "@swimmesberger/elarion-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"

export function JobTime({value}: { readonly value: string | null | undefined }) {
  const labels = useLabels()
  return value === null || value === undefined ? <>{labels.t("jobs.none")}</> : <RelativeTime value={value}/>
}
