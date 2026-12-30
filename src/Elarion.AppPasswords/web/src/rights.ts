// What an account may do for a choice of permissions and roles, computed as the server does (spec 0168, FR-006 and FR-013), so
// that the form shows the effect of a change before it is saved. The server decides what is stored.
import type {Offer, Right} from "./types.js"

/** The rights that a person picks in the form. */
export interface Choice {
  readonly permissions: readonly string[]
  readonly roles: readonly string[]
}

export const NOTHING: Choice = {permissions: [], roles: []}

/** Every permission an account with this choice holds, and each picked one that the application does not declare, by name. */
export function effective({modules}: Offer, {permissions, roles}: Choice): readonly Right[] {
  const offered = modules.flatMap((module) => module.permissions)
  const declared = new Set(offered.map(({permission}) => permission))
  const rights = offered.map((entry): Right => ({
    permission: entry.permission,
    isGiven: permissions.includes(entry.permission),
    roles: entry.roles.filter((role) => roles.includes(role)),
    isOfEverybody: entry.isOfEverybody,
    isDeclared: true,
  }))
  const undeclared = permissions.filter((permission) => !declared.has(permission))
    .map((permission): Right => ({permission, isGiven: true, roles: [], isOfEverybody: false, isDeclared: false}))
  return [...rights, ...undeclared]
    .filter(({isGiven, roles: from, isOfEverybody}) => isGiven || from.length > 0 || isOfEverybody)
    .sort((a, b) => (a.permission < b.permission ? -1 : a.permission > b.permission ? 1 : 0))
}

/** What an account can do with the rights: one that the application does not declare gives nothing. */
export function able(rights: readonly Right[]): readonly string[] {
  return rights.filter(({isDeclared}) => isDeclared).map(({permission}) => permission)
}

/** `all` with `some` added or taken away. */
export function toggle(all: readonly string[], some: readonly string[], on: boolean): readonly string[] {
  return on ? [...new Set([...all, ...some])] : all.filter((one) => !some.includes(one))
}
