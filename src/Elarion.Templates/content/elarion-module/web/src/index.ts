import { createContributionKit } from "@swimmesberger/elarion-contributions"

// The UI module's public entry: its manifest and its route factory. An application finds it among its dependencies by
// the marker in package.json ("elarion": { "module": "TemplateModule" }) with the Vite plugin of
// @swimmesberger/elarion-contributions/vite, and registers its pages with one line: `...routes(rootRoute)`.
export { routes } from "./routes.js"

// The module's vocabulary, written by hand until the module's own client is generated from its operations: its name
// and the permissions its operations require (named like the operations).
export type ModuleName = "TemplateModule"
export type PermissionName = "templateModule.addItem" | "templateModule.listItems"

const { defineModule } = createContributionKit<{ module: ModuleName; permission: PermissionName }>()

// The module's manifest: switched off with the backend module, and contributing nothing yet. Add contributions to the
// shell's extension points here (navigation to "~/", the module's routes wherever the application mounts them), each
// behind the permission its page needs.
export const manifest = defineModule({
  name: "TemplateModule",
  when: { module: "TemplateModule" },
  contributes: [],
})
