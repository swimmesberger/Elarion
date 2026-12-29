// The module's route factory (ADR-0165): the application chooses the parent and, if it must, the path; the module owns
// everything below. Generic in both, so the routes keep the application's types. The top route carries the module's name,
// by which the application's moduleMounts(router) finds where it hangs (ADR-0201). Each page is guarded by the capability it
// reads (a UX projection; the operations enforce their permissions) and is a chunk of its own.
import {lazy} from "react"
import {createRoute, type AnyRoute} from "@tanstack/react-router"
import {createRouteFactoryGuards, type RouteFactory} from "@swimmesberger/elarion-contributions/tanstack-router"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"

const {redirectUnless} = createRouteFactoryGuards<ModuleVocabulary>()

const SettingsPage = lazy(() => import("./SettingsPage.js").then((m) => ({default: m.SettingsPage})))
const SettingPage = lazy(() => import("./SettingPage.js").then((m) => ({default: m.SettingPage})))

export function routes<TParent extends AnyRoute, const TPath extends string = "settings">(
  parent: TParent,
  path: TPath = "settings" as TPath
) {
  const settings = createRoute({
    getParentRoute: () => parent,
    path,
    staticData: {elarion: {module: Modules.Settings}},
    beforeLoad: redirectUnless({module: Modules.Settings, permission: Permissions.settings.list}, "/"),
  })
  const home = createRoute({
    getParentRoute: () => settings,
    path: "/",
    // The router reads a text of digits as a number.
    validateSearch: ({search}: Record<string, unknown>): { readonly search?: string } =>
      typeof search === "string" || typeof search === "number" ? {search: String(search)} : {},
    component: function SettingsRoute() {
      const {search} = home.useSearch()
      const navigate = home.useNavigate()
      return <SettingsPage search={search} onSearch={(next) => void navigate({search: {search: next} as never, replace: true})}/>
    },
  })
  const setting = createRoute({
    getParentRoute: () => settings,
    path: "$settingKey",
    params: {parse: (params: { settingKey: string }) => ({settingKey: params.settingKey})},
    component: function SettingRoute() {
      const {settingKey} = setting.useParams()
      return <SettingPage settingKey={settingKey}/>
    },
  })
  return [settings.addChildren([home, setting])] as const
}

routes satisfies RouteFactory
