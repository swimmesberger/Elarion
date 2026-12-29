// The module's labels, in its own namespace. The application merges them and may override any key.
export const labels = {
  "clients.nav.clients": "Clients",
  "clients.bookTime": "Book time",
  "clients.field.client": "Client",
  "clients.field.client.placeholder": "Select a client…",
  "clients.field.client.empty": "No clients yet.",
  "clients.search": "Search clients",
  "clients.search.none": "Nothing found for “{search}”.",
  "clients.search.similar": "Nothing found for “{search}”. Similar clients:",
  "clients.detail.title": "Client {number}",
} as const satisfies Readonly<Record<string, string>>

export type ClientsLabel = keyof typeof labels
