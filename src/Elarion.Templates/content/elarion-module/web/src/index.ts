import { createContributionKit } from "@swimmesberger/elarion-contributions"
import { Modules, type ModuleVocabulary } from "./generated/vocabulary.js"

// The UI module's public entry: its manifest and its route factory. An application finds it among its dependencies by
// the marker in package.json ("elarion": { "module": "TemplateModule" }) with the Vite plugin of
// @swimmesberger/elarion-contributions/vite, and registers its pages with one line: `...routes(rootRoute)`.
export { routes } from "./routes.js"

// The module's vocabulary, generated with its client from the module's schema (rpc-schema.json, which the module's
// schema test writes): its name and the permissions its operations require, named like the operations. A `when` clause
// naming anything else does not compile.
export type { ModuleName, PermissionName } from "./generated/vocabulary.js"

const { defineModule } = createContributionKit<ModuleVocabulary>()

// The module's manifest: switched off with the backend module, and contributing nothing yet. Add contributions to the
// shell's extension points here (navigation to "~/", the module's routes wherever the application mounts them), each
// behind the permission its page needs, named through the generated `Permissions`.
export const manifest = defineModule({
  name: Modules.TemplateModule,
  when: { module: Modules.TemplateModule },
  contributes: [],
})
