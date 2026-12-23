import "./index.css"
import {createRootRoute, createRoute, createRouter, lazyRouteComponent, Link, Outlet, RouterProvider} from "@tanstack/react-router"
import {StrictMode} from "react"
import {createRoot} from "react-dom/client"
import {rpc} from "./rpc.ts"

const root = createRootRoute({
  component: () => (
    <>
      <header><Link to="/">Notebook</Link></header>
      <main><Outlet/></main>
    </>
  ),
  notFoundComponent: () => <p>There is no such page.</p>,
})

// Each page is a chunk of its own: a content-hashed file below /assets that the browser keeps.
const write = createRoute({
  getParentRoute: () => root,
  path: "/",
  component: lazyRouteComponent(() => import("./WritePage.tsx"), "WritePage"),
})

// /read/welcome is no file: the host answers it with index.html, and this route shows the page. The host's own endpoints
// win over the web UI, so the page's data stays at GET /pages/{slug}.
export const read = createRoute({
  getParentRoute: () => root,
  path: "/read/$slug",
  loader: async ({params}) => ({
    page: await rpc.pages.get({slug: params.slug}),
    comments: await rpc.comments.list({pageSlug: params.slug}),
  }),
  errorComponent: ({error}) => <p role="alert">{error instanceof Error ? error.message : String(error)}</p>,
  component: lazyRouteComponent(() => import("./ReadPage.tsx"), "ReadPage"),
})

const router = createRouter({routeTree: root.addChildren([write, read])})

declare module "@tanstack/react-router" {
  interface Register {
    router: typeof router
  }
}

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <RouterProvider router={router}/>
  </StrictMode>,
)
