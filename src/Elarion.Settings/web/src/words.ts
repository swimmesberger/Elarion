// A setting in words: the application's where it has some, and its declaration's otherwise (spec 0163, FR-032).
import {classifyError, formatValue, type Labels} from "@swimmesberger/elarion-ui-headless"
import type {Setting} from "./types.js"

/** Where the application's words for a setting are. */
export function wordsOf(key: string): string {
  return `settings.${key}`
}

export function titleOf(labels: Labels, {key}: Setting): string {
  return own(labels, `${wordsOf(key)}.label`) ?? key
}

export function descriptionOf(labels: Labels, {key, description}: Setting): string | undefined {
  return own(labels, `${wordsOf(key)}.description`) ?? description ?? undefined
}

export function moduleOf(labels: Labels, module: string | null | undefined): string {
  if (!has(module)) return labels.t("settings.application")
  return own(labels, `settings.module.${module}`) ?? module
}

/** The value in one line, a record as its members; a secret says only whether it is set. */
export function summaryOf(labels: Labels, setting: Setting): string {
  const {field, value, isSecret, hasValue} = setting
  if (isSecret) return labels.t(hasValue ? "settings.secret.set" : "settings.secret.notSet")
  if (field.kind !== "Record" || typeof value !== "object" || value === null) return textOf(labels, field, value, wordsOf(setting.key))
  return (field.members ?? [])
    .map((member) => `${memberTitle(labels, setting.key, member.name)}: ${textOf(labels, member, memberOf(value, member.name), `${wordsOf(setting.key)}.${member.name}`)}`)
    .join(", ")
}

/** One value as text; a choice with the application's word for it. */
export function textOf(labels: Labels, field: Setting["field"], value: unknown, words: string): string {
  return formatValue(field, value, labels, ({name}) => own(labels, `${words}.choice.${name}`) ?? name)
}

export function memberTitle(labels: Labels, key: string, member: string): string {
  return own(labels, `${wordsOf(key)}.${member}.label`) ?? member
}

export function memberOf(value: object, member: string): unknown {
  return (value as Readonly<Record<string, unknown>>)[member]
}

/** Whether a setting is meant by `text`: a part of its key or its description, as declared or in the application's words. */
export function matches(labels: Labels, setting: Setting, text: string): boolean {
  const search = text.trim().toLocaleLowerCase(labels.locale)
  return [setting.key, setting.description, titleOf(labels, setting), descriptionOf(labels, setting)]
    .some((words) => has(words) && words.toLocaleLowerCase(labels.locale).includes(search))
}

/** What to say for a refusal whose kind says too little. */
export function refusalText(error: unknown): string | undefined {
  const {code} = classifyError(error)
  if (code === "settings.application_wide") return "settings.applicationWide"
  return code === "settings.tenant_required" ? "settings.tenantRequired" : undefined
}

export function has<T>(value: T | null | undefined): value is T {
  return value !== null && value !== undefined
}

function own(labels: Labels, key: string): string | undefined {
  return labels.has(key) ? labels.t(key) : undefined
}
