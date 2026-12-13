// The public entry of a packaged UI module (ADR-0165): its manifest and its route factory, and nothing else. The
// marker in package.json ("elarion": { "module": "Help" }) is how the application's Vite plugin finds it; the
// application imports nothing from it but `routes`, for its one typed line. Built like a published module, ESM with
// types (`tsc`, into dist/), so the application sees its declarations and not its source.
import {LifeBuoy} from "lucide-react"
import {createContributionKit} from "@swimmesberger/elarion-contributions"
import {shellNavigation} from "@swimmesberger/elarion-ui-headless/react"

export {routes} from "./routes.js"

// A UI-only module: its own name, no backend module to gate on, no permission.
const {defineModule, contribute} = createContributionKit<{ module: "Help" }>()

export const manifest = defineModule({
  name: "Help",
  contributes: [
    contribute(shellNavigation, [
      // Relative to the module's routes: the registry resolves it against where the application mounted them (ADR-0201).
      {id: "help", label: "Help", icon: LifeBuoy, to: "~/", order: 90},
    ]),
  ],
})
