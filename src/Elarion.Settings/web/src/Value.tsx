import {Fact, Facts, JsonBlock} from "@swimmesberger/elarion-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import type {Setting} from "./types.js"
import {memberOf, memberTitle, textOf, wordsOf} from "./words.js"

/** The value in force of a setting; of a secret only whether there is one. */
export function Value({setting}: { readonly setting: Setting }) {
  const labels = useLabels()
  const {key, field, value, isSecret, hasValue} = setting
  if (isSecret) return <>{labels.t(hasValue ? "settings.secret.set" : "settings.secret.notSet")}</>
  if (typeof value !== "object" || value === null) {
    return <span className="whitespace-pre-wrap">{textOf(labels, field, value, wordsOf(key))}</span>
  }
  if (field.kind !== "Record") return <JsonBlock value={value}/>
  return (
    <Facts>
      {(field.members ?? []).map((member) => {
        const part = memberOf(value, member.name)
        return (
          <Fact key={member.name} label={memberTitle(labels, key, member.name)}>
            {typeof part === "object" && part !== null ? <JsonBlock value={part}/> : textOf(labels, member, part, `${wordsOf(key)}.${member.name}`)}
          </Fact>
        )
      })}
    </Facts>
  )
}
