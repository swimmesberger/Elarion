// The module's route factory (ADR-0165): the application chooses the parent and, if it must, the path; the module owns
// everything below. Generic in both, so the routes keep the application's types. The top route carries the module's name,
// by which the application's moduleMounts(router) finds where it hangs (ADR-0201). Each route is guarded by the capability
// its page reads (a UX projection; the operations enforce their permissions), and each page is a chunk of its own.
import {lazy} from "react"
import {createRoute, type AnyRoute} from "@tanstack/react-router"
import {createRouteFactoryGuards, type RouteFactory} from "@swimmesberger/elarion-contributions/tanstack-router"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"

const {redirectUnless} = createRouteFactoryGuards<ModuleVocabulary>()

const DevicesPage = lazy(() => import("./DevicesPage.js").then((m) => ({default: m.DevicesPage})))
const DevicePage = lazy(() => import("./DevicePage.js").then((m) => ({default: m.DevicePage})))

export function routes<TParent extends AnyRoute, const TPath extends string = "devices">(
  parent: TParent,
  path: TPath = "devices" as TPath
) {
  const devices = createRoute({
    getParentRoute: () => parent,
    path,
    staticData: {elarion: {module: Modules.Devices}},
    beforeLoad: redirectUnless({module: Modules.Devices}, "/"),
  })
  const home = createRoute({
    getParentRoute: () => devices,
    path: "/",
    beforeLoad: redirectUnless({permission: Permissions.devices.list}, "/"),
    component: () => <DevicesPage/>,
  })
  const device = createRoute({
    getParentRoute: () => devices,
    path: "$deviceId",
    params: {parse: (params: { deviceId: string }) => ({deviceId: params.deviceId})},
    beforeLoad: redirectUnless({permission: Permissions.devices.get}, "/"),
    component: function DeviceRoute() {
      const {deviceId} = device.useParams()
      // A device's page starts afresh: an open pairing code never moves to another device.
      return <DevicePage key={deviceId} deviceId={deviceId}/>
    },
  })
  return [devices.addChildren([home, device])] as const
}

routes satisfies RouteFactory
