// What an account may do in effect, and why: the answer to "why may it do that" in one look (spec 0168, SC-003).
import {Badge, Table, TableBody, TableCell, TableHead, TableHeader, TableRow} from "@swimmesberger/elarion-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import type {Right} from "./types.js"

export function RightsTable({rights}: { readonly rights: readonly Right[] }) {
  const labels = useLabels()
  if (rights.length === 0) return <p className="text-sm text-muted-foreground">{labels.t("serviceAccounts.rights.none")}</p>
  return (
    <Table aria-label={labels.t("serviceAccounts.rights")}>
      <TableHeader>
        <TableRow>
          <TableHead>{labels.t("serviceAccounts.rights.permission")}</TableHead>
          <TableHead>{labels.t("serviceAccounts.rights.why")}</TableHead>
        </TableRow>
      </TableHeader>
      <TableBody>
        {rights.map((right) => (
          <TableRow key={right.permission}>
            <TableCell className="font-mono text-xs wrap-anywhere">{right.permission}</TableCell>
            <TableCell><Reasons right={right}/></TableCell>
          </TableRow>
        ))}
      </TableBody>
    </Table>
  )
}

export function Reasons({right: {isGiven, roles, isOfEverybody, isDeclared}}: { readonly right: Right }) {
  const labels = useLabels()
  return (
    <span className="flex flex-wrap gap-1">
      {isGiven && <Badge variant="secondary">{labels.t("serviceAccounts.rights.given")}</Badge>}
      {roles.map((role) => <Badge key={role} variant="secondary">{labels.t("serviceAccounts.rights.role", {role})}</Badge>)}
      {isOfEverybody && <Badge variant="outline">{labels.t("serviceAccounts.rights.everybody")}</Badge>}
      {!isDeclared && <Badge variant="destructive" title={labels.t("serviceAccounts.rights.undeclared.why")}>{labels.t("serviceAccounts.rights.undeclared")}</Badge>}
    </span>
  )
}
