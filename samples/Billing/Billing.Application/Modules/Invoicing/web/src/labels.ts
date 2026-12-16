// The module's labels, in its own namespace. The application merges them and may override any key.
export const labels = {
  "invoicing.nav.invoices": "Invoices",
  "invoicing.invoices.sent": "Invoice email sent",
  "invoicing.invoices.sendFailed": "Invoice email failed",
  "invoicing.invoices.unbilled": "Unbilled time on this client: {duration}",
} as const satisfies Readonly<Record<string, string>>

export type InvoicingLabel = keyof typeof labels
