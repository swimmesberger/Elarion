# @swimmesberger/elarion-ui-headless

Headless UI state bound to [Elarion](https://github.com/swimmesberger/Elarion)'s contracts, and the **shell
contract** a module's pages run in
([ADR-0112](https://github.com/swimmesberger/Elarion/blob/main/docs/decisions/0112-elarion-ships-ui-components.md)).
No markup and no styles: [`@swimmesberger/elarion-ui`](https://github.com/swimmesberger/Elarion/tree/main/src/elarion-ui) renders this state, and an application with
its own design system can render it too.

- **Core** (`@swimmesberger/elarion-ui-headless`): framework-free.
  - `defineElarionClient<RpcMethods>({...})` binds one generated client: its `call`, `rpcMethodInfo`,
    `rpcParamsSchemas`, `queriesInvalidatedBy`, `rpcSortKeys`, `rpcMaxSortLevels`, `rpcPresets`, `rpcLimits`
    and `decisionQuestion`, as far as the generator emitted them.
  - List state (offset, keyset or no paging; sort keys; presets; filters; page sizes within the declared
    limits), command state (pending, decisions, previews, field errors), form state (values, touched,
    client validation against the request schema, required marks from nullability), the schema, limits and text of
    a value the server describes (`valueFieldSchema`, `valueLimits`, `formatValue`), error
    classification by the error's kind (its HTTP status when the kind is unknown), labels and formatting.
- **React** (`/react`): `useList`, `useCommand`, `useCommandForm`, `useCanCall`, and the shell contract:
  `ShellProvider`, `useShell()`, `createShell`, the navigation, capabilities, notifications, confirmation,
  labels, transport and error boundary a module may use, and the shell-owned extension points
  (`shellNavigation`, `shellSettingsSections`, `shellDashboardWidgets`, `shellSearchProviders`,
  `shellQuickActions`, `shellRecordPages`, `shellRelatedLinks`) with their payload types. `RecordLink` and `RelatedLinks` lead
  from a record to other modules' pages, `useShellSearch` asks every search provider, and `navigationTree` groups the
  navigation by its sections, `operationsSection` for the operator modules among them.
- **TanStack Router** (`/tanstack-router`): `createRouterNavigation(router)`, the shell's navigation over a
  TanStack router.

Peers: `@swimmesberger/elarion-contributions`; `react`, `@tanstack/react-query` and `@tanstack/react-router`
are optional peers, needed by the subpaths that use them.

```bash
npm install @swimmesberger/elarion-ui-headless @swimmesberger/elarion-contributions @tanstack/react-query
```

## Bind the client, provide the shell

```ts
// lib/rpc.ts
import { createRpcClient, queriesInvalidatedBy, rpcMethodInfo } from "./generated/rpc-client"
import { rpcLimits, rpcParamsSchemas } from "./generated/rpc-schemas"
import type { RpcMethods } from "./generated/rpc-types"
import { defineElarionClient } from "@swimmesberger/elarion-ui-headless"

export const api = defineElarionClient<RpcMethods>({
  call: createRpcClient().call, // the url defaults to the prefix the schema was exported with
  methodInfo: rpcMethodInfo,
  paramsSchemas: rpcParamsSchemas,
  invalidatedBy: queriesInvalidatedBy,
  limits: rpcLimits,
})
```

```tsx
// The application implements the shell once; modules only ask it.
const shell = createShell({
  navigation: createRouterNavigation(router),
  capabilities,                      // the session snapshot (a CapabilityReader)
  notify: ({ kind, title }) => toast[kind](title),
  confirm,                           // e.g. useConfirmDialog() from @swimmesberger/elarion-ui
  labels: createLabels({ locale: "de-AT", messages }),
  transport: { rpcUrl: "/rpc" },
})

<QueryClientProvider client={queryClient}>
  <ShellProvider value={shell}>{app}</ShellProvider>
</QueryClientProvider>
```

## Lists and commands

```tsx
const list = useList(api, "invoices.list")            // offset paging, sort keys and presets from the schema
list.toggleSort("dueDate"); list.applyPreset("overdue"); list.next()

const command = useCommand(api, "invoices.create", { successMessage: "Invoice created" })
const form = useCommandForm(command, { initialValues: { number: "", amountCents: 0 } })
form.field("number")   // value, error, required, onChange, onBlur
```

The list's query key is `[method, params]`, the key of the generated `invalidationKeys`, so a successful command
makes every page of the lists it touches stale. A command's `allowed` and a list's `canCall` read the method's
requirements; they hide or disable, and the operation still enforces. `refusalText(labels, decision)` says what is
missing.

## Vite

The hooks must resolve to the application's single React and QueryClient context. When the packages are linked
(a `file:` dependency) add them to `resolve.dedupe` and `optimizeDeps.include`, as the contributions package
describes.
