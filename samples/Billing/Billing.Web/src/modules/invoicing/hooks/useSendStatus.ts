import {useEffect} from "react"
import {useQuery} from "@tanstack/react-query"
import {useShell} from "@swimmesberger/elarion-ui-headless/react"
import {billing} from "@/lib/rpc"

const SETTLED = new Set(["Succeeded", "Failed", "Cancelled"])

/** Polls an invoice's background send job and tells the person, through the shell, how it ended. */
export function useSendStatus(jobId: string | undefined) {
  const {notify, labels} = useShell()
  const status = useQuery({
    queryKey: ["invoices.sendStatus", {jobId}],
    enabled: jobId !== undefined,
    queryFn: ({signal}) => billing.call("invoices.sendStatus", {jobId: jobId!}, {signal}),
    // Poll while the job is still working; stop once it settles.
    refetchInterval: (query) => (query.state.data && SETTLED.has(query.state.data.status) ? false : 1500),
  })
  const settled = status.data?.status
  useEffect(() => {
    if (settled === "Succeeded") notify({kind: "success", title: labels.t("billing.invoices.sent")})
    if (settled === "Failed") notify({kind: "error", title: labels.t("billing.invoices.sendFailed")})
  }, [settled, notify, labels])
  return status
}
