// What the account may do after the change that the form holds, beside what it may do now (spec 0168, FR-013).
import {useMemo} from "react"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {able, effective, type Choice} from "./rights.js"
import {RightsTable} from "./RightsTable.js"
import type {Offer} from "./types.js"

export function Effect({offer, stored, value}: { readonly offer: Offer; readonly stored: Choice; readonly value: Choice }) {
  const labels = useLabels()
  const {rights, gained, lost, kept} = useMemo(() => {
    const next = effective(offer, value)
    const before = able(effective(offer, stored))
    const after = able(next)
    return {
      rights: next,
      gained: after.filter((permission) => !before.includes(permission)),
      lost: before.filter((permission) => !after.includes(permission)),
      // Taken away, and a role or everybody's right still gives it: nothing changes, which would surprise.
      kept: stored.permissions.filter((permission) => !value.permissions.includes(permission) && after.includes(permission)),
    }
  }, [offer, stored, value])
  const list = (label: string, permissions: readonly string[]) => permissions.length > 0 && (
    <p><span className="font-medium">{labels.t(label)}:</span> <span className="font-mono text-xs wrap-anywhere">{permissions.join(", ")}</span></p>
  )
  return (
    <section aria-label={labels.t("serviceAccounts.form.effect")} className="flex flex-col gap-2 rounded-lg border px-4 py-3 text-sm">
      <h2 className="font-medium">{labels.t("serviceAccounts.form.effect")}</h2>
      <div role="status" className="flex flex-col gap-1">
        {gained.length + lost.length === 0 && <p>{labels.t("serviceAccounts.form.effect.same")}</p>}
        {list("serviceAccounts.form.effect.new", gained)}
        {list("serviceAccounts.form.effect.lost", lost)}
        {list("serviceAccounts.form.effect.kept", kept)}
      </div>
      {rights.length > 0 && (
        <details>
          <summary className="cursor-pointer text-muted-foreground">
            {labels.t("serviceAccounts.form.effect.count", {count: labels.formatNumber(able(rights).length)})}
          </summary>
          <RightsTable rights={rights}/>
        </details>
      )}
    </section>
  )
}
