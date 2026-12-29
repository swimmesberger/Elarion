# @swimmesberger/elarion-ui

Styled React components for [Elarion](https://github.com/swimmesberger/Elarion) applications
([ADR-0112](https://github.com/swimmesberger/Elarion/blob/main/docs/decisions/0112-elarion-ships-ui-components.md)):
Elarion owns the behaviour and the structure, the application owns the look.

- **`theme.css`**: shadcn/ui's token names (`--background`, `--primary`, `--muted`, `--destructive`, `--border`,
  `--ring`, `--radius`, `--chart-*`, `--sidebar-*`, …) with neutral light and dark values, mapped to Tailwind CSS
  v4 utilities, and two tones of Elarion's own, `--success` and `--warning`. It also points Tailwind at this package's components. Density follows Tailwind's `--spacing`.
- **Primitives** with shadcn/ui's component APIs, on Radix: button, input, textarea, select, checkbox, switch,
  label, dialog, alert dialog, popover, dropdown menu, tabs, tooltip, badge, card, skeleton, table.
- **`CopyButton`** (and `copyText`), which also copies under plain `http` and in a dialog, and **`SegmentedControl`**, one
  of a few choices side by side as radio buttons.
- **`Alert`** (a message in the page), **`Facts`** and **`Fact`** (labelled values), **`Progress`**, and **`RelativeTime`**,
  which stays right while the page is open and shows the exact time too.
- **`SecretInput`**, hidden until the person asks to see it, and copied without being shown.
- **Bound components**, rendering the state of
  [`@swimmesberger/elarion-ui-headless`](https://github.com/swimmesberger/Elarion/tree/main/src/elarion-ui-headless):
  - `DataTable`, `PresetChips`, `Pager` over a `useList` handle: server paging, sorting from the method's sort keys,
    presets, row actions gated by the method's requirements, bulk actions on the selection, loading, empty and error
    states;
  - `GatedButton`, which stays in its place when the caller may not use it and says what is missing;
  - `CommandForm` and its fields over a `useCommandForm` handle: client validation against the request schema,
    required marks, server field errors, `SecretField` among them, and `ValueFormField` for a value the server
    describes; `Field` is the same labelled field without a form;
  - `ConfirmDialog` and `useConfirmDialog`, which stay open while the action runs and show its error; `DecisionDialog`,
    `PreviewDialog`;
  - `useToaster`, the shell's `notify` and the notifications it shows;
  - `QueryState` (loading, failed, loaded), `ErrorState` (by the error's kind; `compact` beside other content),
    `EmptyState`, `PageHeader`.

Peers: `react`, `react-dom`, `@tanstack/react-query`, `lucide-react`, `@swimmesberger/elarion-ui-headless`,
`@swimmesberger/elarion-contributions`, and `tailwindcss` 4.

```bash
npm install @swimmesberger/elarion-ui @swimmesberger/elarion-ui-headless @swimmesberger/elarion-contributions \
  @tanstack/react-query lucide-react
```

## Theme

```css
@import "tailwindcss";
@import "@swimmesberger/elarion-ui/theme.css";

:root {
  --primary: oklch(0.55 0.18 250);
  --radius: 0.375rem;
}
```

An application already themed for shadcn/ui keeps its stylesheet. Dark mode is the `.dark` class on an
ancestor, best the root element; `theme.css` sets `color-scheme` with it, so date fields and scroll bars are dark too.

## A list page

```tsx
import { useList } from "@swimmesberger/elarion-ui-headless/react"
import { DataTable, defineColumns } from "@swimmesberger/elarion-ui"

const columns = defineColumns<Invoice>((c) => [
  c.text("number", { label: "Number" }),
  c.money("totalCents", { label: "Total", currency: (row) => row.currency, minorUnits: true }),
  c.date("dueDate", { label: "Due" }),
])

export function InvoicesPage() {
  const list = useList(api, "invoices.list")
  return <DataTable list={list} columns={columns} label="Invoices" />
}
```

## A form

```tsx
const command = useCommand(api, "clients.create", { successMessage: "Client created" })
const form = useCommandForm(command, { initialValues: { name: "", email: "" } })

<CommandForm form={form} submitLabel="Create">
  <TextField name="name" label="Name" />
  <TextField name="email" label="Email" type="email" />
</CommandForm>
```

The components run inside the shell contract's `ShellProvider` and a `QueryClientProvider`; see the
[UI packages page](https://elarion.wimmesberger.dev/docs/concepts/frontend-modules/ui-packages).
