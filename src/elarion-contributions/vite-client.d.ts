// The types of the virtual module the `/vite` plugin serves (ADR-0165). Reference them once in the application, for
// example in `src/vite-env.d.ts`:
//
//   /// <reference types="@swimmesberger/elarion-contributions/vite-client" />

declare module "virtual:elarion-ui-modules" {
  import type {PackagedUiModule} from "@swimmesberger/elarion-contributions"
  import type {RouteFactory} from "@swimmesberger/elarion-contributions/tanstack-router"

  /** The packaged UI modules among the application's dependencies, in the order of their package names. */
  export const uiModules: ReadonlyArray<PackagedUiModule<RouteFactory>>
}
