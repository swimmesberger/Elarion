// A new service account. The page of the agents leads here with an address that turns app passwords off (spec 0168, FR-015).
import {PageHeader} from "@swimmesberger/elarion-ui"
import {ShellLink, useCanCall, useLabels, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {CreateForm} from "./AccountForm.js"
import {useAppPasswordsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"

export function NewAccountPage({allowsAppPasswords}: { readonly allowsAppPasswords: boolean }) {
  const client = useAppPasswordsClient()
  const labels = useLabels()
  const {navigation} = useShell()
  const mayGet = useCanCall(client, "serviceAccounts.get").allowed
  const home = () => navigation.navigate("~/", {module: Modules.AppPasswords})
  return (
    <section>
      <PageHeader
        back={<ShellLink module={Modules.AppPasswords} to="~/" className="hover:text-foreground">{labels.t("serviceAccounts.back")}</ShellLink>}
        title={labels.t("serviceAccounts.create.title")} description={labels.t("serviceAccounts.create.what")}
      />
      <CreateForm
        allowsAppPasswords={allowsAppPasswords} onCancel={home}
        onCreated={({account}) => mayGet
          ? navigation.navigate("~/$accountId", {module: Modules.AppPasswords, params: {accountId: account.id}})
          : home()}
      />
    </section>
  )
}
