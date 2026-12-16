// The public entry of the TemplateModule UI package. It exports the manifest, the route factory, the labels, the
// extension points, the vocabulary and the UI entry components another module may render, and never the client, a
// data hook or a page path: another module reaches this module's data through its own backend, and its pages through
// this module's links. An application finds the package among its dependencies by the marker in package.json
// ("elarion": { "module": "TemplateModule" }) with the Vite plugin of @swimmesberger/elarion-contributions/vite, and
// registers its pages with one line: `...routes(rootRoute)`.
import {shellNavigation} from "@swimmesberger/elarion-ui-headless/react"
import {Modules} from "./generated/vocabulary.js"
import {contribute, defineModule} from "./kit.js"

export {routes} from "./routes.js"
export {labels} from "./labels.js"

// The module's vocabulary, generated with its client from the module's schema: the `Modules` constant, and `Permissions`,
// `Flags` and `Roles` when the module has any (the generator writes a constant only for an axis with names), with the
// `ModuleName`, `PermissionName`, `FlagName`, `RoleName` and `ModuleVocabulary` types. A UI package that depends on
// this one merges its ModuleVocabulary into its own (MergeVocabularies).
export * from "./generated/vocabulary.js"

// Switched off with the backend module. The navigation item's target is relative to the module's routes ("~/"): the
// application's registry resolves it against where the application mounted them.
export const manifest = defineModule({
  name: Modules.TemplateModule,
  when: {module: Modules.TemplateModule},
  contributes: [
    contribute(shellNavigation, [
      {id: "template-module", label: "templateModule.nav", to: "~/", order: 100},
    ]),
  ],
})
