// The choice of what an account gets: roles, permission sets first, and the single permissions of each module behind them (spec
// 0168, FR-011 and FR-013). What the person cannot give is shown and locked; what the account has already can always be taken away
// and put back while the form is open.
import {useId, useState, type ReactNode} from "react"
import {Badge, Checkbox, Input} from "@swimmesberger/elarion-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {toggle, type Choice} from "./rights.js"
import type {Offer, OfferedModule} from "./types.js"

interface RightsFieldProps {
  readonly offer: Offer
  /** What the stored account has. */
  readonly stored: Choice
  readonly value: Choice
  readonly onChange: (value: Choice) => void
}

export function RightsField({offer, stored, value, onChange}: RightsFieldProps) {
  const labels = useLabels()
  const [search, setSearch] = useState("")
  const text = search.trim().toLocaleLowerCase()
  const has = (...words: readonly (string | null | undefined)[]) => words.some((word) => word?.toLocaleLowerCase().includes(text))
  const nameOf = (kind: "module" | "role", name: string) =>
    labels.has(`serviceAccounts.${kind}.${name}`) ? labels.t(`serviceAccounts.${kind}.${name}`) : name

  const roles = [
    ...offer.roles,
    ...stored.roles.filter((role) => !offer.roles.some((one) => one.role === role)).map((role) => ({role, canGive: false})),
  ]
  const declared = new Set(offer.modules.flatMap(({permissions}) => permissions.map(({permission}) => permission)))
  const undeclared = stored.permissions.filter((permission) => !declared.has(permission))
  const setPermissions = (some: readonly string[], on: boolean) => onChange({...value, permissions: toggle(value.permissions, some, on)})

  const modules = offer.modules.flatMap((module): readonly OfferedModule[] => {
    if (text === "" || has(module.module, nameOf("module", module.module))) return [module]
    const found = {
      ...module,
      sets: module.sets.filter((set) => has(set.id, set.label, set.description)),
      permissions: module.permissions.filter(({permission}) => has(permission)),
    }
    return found.sets.length + found.permissions.length === 0 ? [] : [found]
  })
  return (
    <div className="flex flex-col gap-6">
      {roles.length > 0 && (
        <Group title={labels.t("serviceAccounts.form.roles")}>
          {roles.map(({role, canGive}) => (
            <Option
              key={role} label={nameOf("role", role)} checked={value.roles.includes(role)} locked={!canGive && !stored.roles.includes(role)}
              onChange={(on) => onChange({...value, roles: toggle(value.roles, [role], on)})}
            />
          ))}
        </Group>
      )}
      <Group title={labels.t("serviceAccounts.form.permissions")} description={labels.t("serviceAccounts.form.permissions.what")}>
        <Input
          type="search" className="max-w-sm" value={search} onChange={(event) => setSearch(event.target.value)}
          aria-label={labels.t("serviceAccounts.form.search")} placeholder={labels.t("serviceAccounts.form.search")}
          // Enter would send the form.
          onKeyDown={(event) => {
            if (event.key === "Enter") event.preventDefault()
          }}
        />
        {modules.length === 0 && <p role="status" className="text-sm text-muted-foreground">{labels.t("serviceAccounts.form.noMatch")}</p>}
        {modules.map((module) => (
          <Module
            key={module.module} title={nameOf("module", module.module)} module={module} open={text !== ""} stored={stored.permissions}
            value={value.permissions} onChange={setPermissions}
          />
        ))}
      </Group>
      {undeclared.length > 0 && (
        <Group title={labels.t("serviceAccounts.form.undeclared")} description={labels.t("serviceAccounts.rights.undeclared.why")}>
          {undeclared.map((permission) => (
            <Option
              key={permission} label={permission} mono checked={value.permissions.includes(permission)} locked={false}
              onChange={(on) => setPermissions([permission], on)}
            />
          ))}
        </Group>
      )}
    </div>
  )
}

function Module({title, module: {sets, permissions}, open, stored, value, onChange}: {
  readonly title: string
  readonly module: OfferedModule
  /** Whether the single permissions show, because the person searches. */
  readonly open: boolean
  readonly stored: readonly string[]
  readonly value: readonly string[]
  readonly onChange: (some: readonly string[], on: boolean) => void
}) {
  const labels = useLabels()
  const givable = new Set(permissions.filter(({canGive}) => canGive).map(({permission}) => permission))
  const locked = (permission: string) => !givable.has(permission) && !stored.includes(permission)
  const picked = permissions.filter(({permission}) => value.includes(permission)).length
  const singles = permissions.map(({permission}) => (
    <Option
      key={permission} label={permission} mono checked={value.includes(permission)} locked={locked(permission)}
      onChange={(on) => onChange([permission], on)}
    />
  ))
  return (
    <fieldset className="flex flex-col gap-2 rounded-lg border px-4 py-3">
      <legend className="px-1 text-sm font-medium">{title}</legend>
      {sets.map((set) => {
        const held = set.permissions.filter((permission) => value.includes(permission)).length
        const all = held > 0 && held === set.permissions.length
        return (
          <Option
            key={set.id} label={set.label} description={set.description ?? undefined} checked={all ? true : held > 0 ? "indeterminate" : false}
            // A set can be given when each part of it can, and taken away whenever the account has some of it.
            locked={!set.canGive && !set.permissions.every((permission) => value.includes(permission) || stored.includes(permission))}
            onChange={(on) => onChange(set.permissions, on)}
          />
        )
      })}
      {sets.length === 0 ? singles : permissions.length > 0 && (
        <details open={open || undefined}>
          <summary className="cursor-pointer text-sm text-muted-foreground">
            {labels.t("serviceAccounts.form.single", {count: labels.formatNumber(picked), total: labels.formatNumber(permissions.length)})}
          </summary>
          <div className="mt-2 flex flex-col gap-2">{singles}</div>
        </details>
      )}
    </fieldset>
  )
}

function Group({title, description, children}: { readonly title: string; readonly description?: string; readonly children: ReactNode }) {
  const id = useId()
  return (
    <div role="group" aria-labelledby={id} className="flex flex-col gap-2">
      <h2 id={id} className="text-sm font-medium">{title}</h2>
      {description !== undefined && <p className="text-sm text-muted-foreground">{description}</p>}
      {children}
    </div>
  )
}

/** A checkbox with its name beside it and what is to say about it below. */
export function Option({label, description, mono = false, checked, locked = false, onChange}: {
  readonly label: string
  readonly description?: string
  readonly mono?: boolean
  readonly checked: boolean | "indeterminate"
  /** Whether the person cannot change it, because they do not hold the right themselves. */
  readonly locked?: boolean
  readonly onChange: (on: boolean) => void
}) {
  const labels = useLabels()
  const id = useId()
  return (
    <div className="flex items-start gap-2 text-sm">
      <Checkbox
        id={id} className="mt-0.5" checked={checked} disabled={locked} aria-describedby={description !== undefined || locked ? `${id}-what` : undefined}
        onCheckedChange={(next) => onChange(next === true)}
      />
      <div className="min-w-0">
        <label htmlFor={id} className={mono ? "font-mono text-xs wrap-anywhere" : undefined}>{label}</label>
        {(description !== undefined || locked) && (
          <div id={`${id}-what`} className="text-muted-foreground">
            {description}
            {locked && <Badge variant="outline" className={description === undefined ? undefined : "ml-2"}>{labels.t("serviceAccounts.form.notHeld")}</Badge>}
          </div>
        )}
      </div>
    </div>
  )
}
