import {useEffect} from "react"
import {useQuery} from "@tanstack/react-query"
import {useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useInvoicingClient} from "../generated/module-client.js"

// What the mailer knows of a mail (MailState). Captured is a host without a mail service, as in development.
const SENT = ["Accepted", "Sent", "Delivered", "Captured"]
const NOT_SENT = ["Bounced", "Failed", "Expired", "Uncertain"]

/** Asks for an invoice's mail until the mail service took it, and tells the person, through the shell, how it ended. */
export function useSendStatus(invoiceId: string | undefined) {
  const {notify, labels} = useShell()
  const client = useInvoicingClient()
  const status = useQuery({
    queryKey: ["invoices.sendStatus", {invoiceId}],
    enabled: invoiceId !== undefined,
    queryFn: ({signal}) => client.call("invoices.sendStatus", {invoiceId: invoiceId!}, {signal}),
    refetchInterval: (query) => (query.state.data === undefined || query.state.data.mail === "Waiting" ? 1500 : false),
  })
  const mail = status.data?.mail
  const sent = mail != null && SENT.includes(mail)
  const failed = mail != null && NOT_SENT.includes(mail)

  useEffect(() => {
    if (sent) notify({kind: "success", title: labels.t("invoicing.invoices.sent")})
  }, [sent, notify, labels])
  useEffect(() => {
    if (failed) notify({kind: "error", title: labels.t("invoicing.invoices.sendFailed")})
  }, [failed, notify, labels])
  return status
}
