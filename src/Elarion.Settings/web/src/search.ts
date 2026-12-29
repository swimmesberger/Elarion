// What the application's search finds of this module: the settings whose key or description holds the text, also in the
// application's words, which the server does not know. An application has tens of settings, so all of them are read.
import {isId, isTraceId} from "@swimmesberger/elarion-ui-headless"
import type {SearchContext, SearchResult} from "@swimmesberger/elarion-ui-headless/react"
import {createSettingsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"
import {descriptionOf, matches, titleOf} from "./words.js"

const LEAST_CHARACTERS = 2
const MOST = 5

export async function searchSettings(text: string, {signal, transport, labels}: SearchContext): Promise<readonly SearchResult[]> {
  if (text.length < LEAST_CHARACTERS || isId(text) || isTraceId(text)) return []
  const {settings} = await createSettingsClient(transport).call("settings.list", {}, {signal})
  return settings.filter((setting) => matches(labels, setting, text)).slice(0, MOST).map((setting) => ({
    id: setting.key, title: titleOf(labels, setting), description: descriptionOf(labels, setting),
    to: "~/$settingKey", module: Modules.Settings, params: {settingKey: setting.key},
  }))
}
