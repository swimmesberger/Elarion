import {createUpdateWatcher} from "@swimmesberger/elarion-pwa"

/**
 * An open page reloads into a new deployment when the user goes to another page, never under a form. It asks whether one is there
 * when it returns to the foreground, and when the API names a build it did not have before: every client gets
 * `updates.serverBuild` (rpc.ts, and the shell's transport for the modules).
 */
export const updates = createUpdateWatcher({
  currentVersion: __APP_VERSION__,
  // The dev server replaces modules itself and publishes no version.
  enabled: import.meta.env.PROD,
})
