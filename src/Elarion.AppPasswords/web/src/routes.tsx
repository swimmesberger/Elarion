// The module's route factory (ADR-0165): the application chooses the parent and, if it must, the path; the module owns
// everything below. The top route carries the module's name, by which the application's moduleMounts(router) finds where it hangs
// (ADR-0201). Each page is guarded by the capability it reads (a UX projection; the operations enforce their permissions) and is
// a chunk of its own.
import {lazy} from "react"
import {createRoute, type AnyRoute} from "@tanstack/react-router"
import {createRouteFactoryGuards, type RouteFactory} from "@swimmesberger/elarion-contributions/tanstack-router"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"

const {redirectUnless} = createRouteFactoryGuards<ModuleVocabulary>()

const AccountsPage = lazy(() => import("./AccountsPage.js").then((m) => ({default: m.AccountsPage})))
const AccountPage = lazy(() => import("./AccountPage.js").then((m) => ({default: m.AccountPage})))
const NewAccountPage = lazy(() => import("./NewAccountPage.js").then((m) => ({default: m.NewAccountPage})))

export function routes<TParent extends AnyRoute, const TPath extends string = "service-accounts">(
  parent: TParent,
  path: TPath = "service-accounts" as TPath
) {
  const accounts = createRoute({
    getParentRoute: () => parent,
    path,
    staticData: {elarion: {module: Modules.AppPasswords}},
    beforeLoad: redirectUnless({module: Modules.AppPasswords}, "/"),
  })
  const home = createRoute({
    getParentRoute: () => accounts,
    path: "/",
    beforeLoad: redirectUnless({permission: Permissions.serviceAccounts.list}, "/"),
    component: AccountsPage,
  })
  const create = createRoute({
    getParentRoute: () => accounts,
    path: "new",
    beforeLoad: redirectUnless({permission: Permissions.serviceAccounts.create}, "/"),
    // The page of the agents leads here with app passwords off. The router reads the text of an address as a boolean, and a link
    // inside the application hands it on as the text.
    validateSearch: ({appPasswords}: Record<string, unknown>): { readonly appPasswords?: boolean } =>
      appPasswords === false || appPasswords === "false" ? {appPasswords: false} : {},
    component: function NewAccountRoute() {
      const {appPasswords} = create.useSearch()
      return <NewAccountPage allowsAppPasswords={appPasswords !== false}/>
    },
  })
  const account = createRoute({
    getParentRoute: () => accounts,
    path: "$accountId",
    beforeLoad: redirectUnless({permission: Permissions.serviceAccounts.get}, "/"),
    params: {parse: (params: { accountId: string }) => ({accountId: params.accountId})},
    component: function AccountRoute() {
      const {accountId} = account.useParams()
      return <AccountPage key={accountId} id={accountId}/>
    },
  })
  return [accounts.addChildren([home, create, account])] as const
}

routes satisfies RouteFactory
