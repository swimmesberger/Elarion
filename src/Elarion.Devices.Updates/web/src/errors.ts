import {classifyError} from "@swimmesberger/elarion-ui-headless"

const CODES: Readonly<Record<string, string>> = {
  "device_update.release_not_found": "deviceUpdates.error.releaseNotFound",
  "device_update.rollout_not_found": "deviceUpdates.error.rolloutNotFound",
  "device_update.application_wide": "deviceUpdates.error.applicationWide",
}

/** The module's text for an error of its own; undefined for any other, whose own words say more. */
export function updatesErrorText(error: unknown): string | undefined {
  return CODES[classifyError(error).code]
}
