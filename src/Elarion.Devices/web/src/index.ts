// The public entry of the Devices UI package: its manifest, its route factory, its labels and the extension point where an
// application adds what it knows about a device kind. Nothing else is exported, not the client, a data hook or a page
// path; `exports` in package.json blocks deep imports. An application finds the package among its dependencies by the
// marker in package.json ("elarion": { "module": "Devices" }) with the Vite plugin of
// @swimmesberger/elarion-contributions/vite, mounts the routes with one line and merges the labels.
import {Router} from "lucide-react"
import {createContributionKit} from "@swimmesberger/elarion-contributions"
import {shellNavigation} from "@swimmesberger/elarion-ui-headless/react"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"

export {routes} from "./routes.js"
export {labels, type DevicesLabel} from "./labels.js"
export {deviceKinds, type DeviceKindContribution, type DevicePanelProps} from "./kinds.js"
export type {Device, DeviceConfiguration, PairingCode} from "./client.js"

// The module's vocabulary, generated with its client from the module's schema: its name and the permissions its
// operations require, named like the operations (ADR-0141).
export type {ModuleName, PermissionName, ModuleVocabulary} from "./generated/vocabulary.js"
export {Modules, Permissions} from "./generated/vocabulary.js"

const {defineModule, contribute} = createContributionKit<ModuleVocabulary>()

// Switched off with the backend module; the navigation item shows to a caller who may list the devices. Its target is
// relative to the module's routes ("~/"), resolved against where the application mounted them (ADR-0201). Its id,
// `devices.devices`, is what an application places it by (ADR-0216).
export const manifest = defineModule({
  name: Modules.Devices,
  when: {module: Modules.Devices},
  contributes: [
    contribute(shellNavigation, [
      {
        id: "devices.devices",
        label: "devices.nav.devices",
        icon: Router,
        to: "~/",
        order: 80,
        when: {permission: Permissions.devices.list},
      },
    ]),
  ],
})
