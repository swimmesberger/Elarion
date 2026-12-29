import {Badge} from "@swimmesberger/elarion-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import type {Setting} from "./types.js"
import {has} from "./words.js"

/** What stands out about a setting: that it is a secret, and what is wrong with its value. */
export function Badges({setting: {isSecret, isOutOfLimits, unreadableReason}}: { readonly setting: Setting }) {
  const labels = useLabels()
  return (
    <>
      {isSecret && <Badge variant="outline">{labels.t("settings.badge.secret")}</Badge>}
      {isOutOfLimits && <Badge variant="destructive">{labels.t("settings.badge.outOfLimits")}</Badge>}
      {has(unreadableReason) && <Badge variant="destructive">{labels.t("settings.badge.unreadable")}</Badge>}
    </>
  )
}
