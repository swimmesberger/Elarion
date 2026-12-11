import {useEffect, useState} from "react"
import {useQuery} from "@tanstack/react-query"
import {useShell} from "@swimmesberger/elarion-ui-headless/react"
import {billing} from "@/lib/rpc"

// The send job retries for a few minutes (InvoiceEmailPolicy); stop polling after that.
const GIVE_UP_AFTER_MS = 5 * 60 * 1000

/** Polls an invoice until its email went out and tells the person, through the shell, how it ended. */
export function useSendStatus(invoiceId: string | undefined) {
  const {notify, labels} = useShell()
  const [gaveUp, setGaveUp] = useState(false)
  const status = useQuery({
    queryKey: ["invoices.sendStatus", {invoiceId}],
    enabled: invoiceId !== undefined && !gaveUp,
    queryFn: ({signal}) => billing.call("invoices.sendStatus", {invoiceId: invoiceId!}, {signal}),
    // Poll while the invoice is still a draft; stop once it is sent.
    refetchInterval: (query) => (query.state.data?.status === "Sent" ? false : 1500),
  })
  const sent = status.data?.status === "Sent"

  useEffect(() => {
    setGaveUp(false)
    if (invoiceId === undefined) return
    const timer = setTimeout(() => setGaveUp(true), GIVE_UP_AFTER_MS)
    return () => clearTimeout(timer)
  }, [invoiceId])
  useEffect(() => {
    if (sent) notify({kind: "success", title: labels.t("billing.invoices.sent")})
  }, [sent, notify, labels])
  useEffect(() => {
    if (gaveUp && !sent) notify({kind: "error", title: labels.t("billing.invoices.sendFailed")})
  }, [gaveUp, sent, notify, labels])
  return status
}
