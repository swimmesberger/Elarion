// The choice of a kind: among those the application declares, or as text for an application that declares none and for a
// caller who may not read them.
import {SelectField, TextField} from "@swimmesberger/elarion-ui"
import {useDeclaredKinds, useKindName} from "./kinds.js"

export function KindField({name}: { readonly name: string }) {
  const kinds = useDeclaredKinds()
  const nameOf = useKindName()
  return kinds.length === 0
    ? <TextField name={name} label="devices.kind"/>
    : <SelectField name={name} label="devices.kind" options={kinds.map((kind) => ({value: kind.name, label: nameOf(kind.name)}))}/>
}
