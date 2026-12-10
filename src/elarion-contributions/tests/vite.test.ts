/// <reference types="node" />
import {mkdirSync, mkdtempSync, rmSync, writeFileSync} from "node:fs"
import {tmpdir} from "node:os"
import path from "node:path"
import {afterEach, beforeEach, describe, expect, it} from "vitest"
import {addTailwindSources, elarionUiModules, findUiModules, uiModulesCode, uiModulesId} from "../src/vite.js"

let workspace: string
let application: string

function writePackage(directory: string, manifest: object) {
  mkdirSync(directory, {recursive: true})
  writeFileSync(path.join(directory, "package.json"), JSON.stringify(manifest))
}

function install(name: string, manifest: object = {}, at = application) {
  writePackage(path.join(at, "node_modules", ...name.split("/")), {name, ...manifest})
}

beforeEach(() => {
  // A workspace whose root node_modules holds a hoisted package, and the application inside it.
  workspace = mkdtempSync(path.join(tmpdir(), "elarion-ui-modules-"))
  application = path.join(workspace, "apps", "web")
})

afterEach(() => {
  rmSync(workspace, {recursive: true, force: true})
})

describe("findUiModules", () => {
  it("takes the marked dependencies and development dependencies, sorted by package name", () => {
    writePackage(application, {
      dependencies: {"@acme/time-tracking": "^1.0.0", react: "^19.0.0", "not-installed": "^1.0.0"},
      devDependencies: {"@acme/documents": "^1.0.0"},
    })
    install("@acme/time-tracking", {elarion: {module: "TimeTracking"}})
    install("react")
    install("@acme/documents", {elarion: {module: "Documents"}}, workspace)

    expect(findUiModules(application)).toEqual([
      {
        package: "@acme/documents",
        module: "Documents",
        directory: path.join(workspace, "node_modules", "@acme", "documents"),
      },
      {
        package: "@acme/time-tracking",
        module: "TimeTracking",
        directory: path.join(application, "node_modules", "@acme", "time-tracking"),
      },
    ])
  })

  it("reads the nearest package.json at or above the root", () => {
    writePackage(application, {dependencies: {"@acme/time-tracking": "^1.0.0"}})
    install("@acme/time-tracking", {elarion: {module: "TimeTracking"}})
    mkdirSync(path.join(application, "client"))

    expect(findUiModules(path.join(application, "client")).map((module) => module.module)).toEqual(["TimeTracking"])
  })

  it("ignores a package whose elarion field carries no module", () => {
    writePackage(application, {dependencies: {"@acme/tooling": "^1.0.0"}})
    install("@acme/tooling", {elarion: {}})

    expect(findUiModules(application)).toEqual([])
  })

  it("rejects a marker that does not name its module", () => {
    writePackage(application, {dependencies: {"@acme/time-tracking": "^1.0.0"}})
    install("@acme/time-tracking", {elarion: {module: ""}})

    expect(() => findUiModules(application)).toThrow(
      'The package "@acme/time-tracking" marks itself as an Elarion UI module, but "elarion.module" in its ' +
      'package.json is not the module\'s name'
    )
  })

  it("rejects two packages that are the same module", () => {
    writePackage(application, {dependencies: {"@acme/time-tracking": "^1.0.0", "@other/time-tracking": "^1.0.0"}})
    install("@acme/time-tracking", {elarion: {module: "TimeTracking"}})
    install("@other/time-tracking", {elarion: {module: "TimeTracking"}})

    expect(() => findUiModules(application)).toThrow(
      'The packages "@acme/time-tracking" and "@other/time-tracking" are both the UI module "TimeTracking".'
    )
  })
})

describe("uiModulesCode", () => {
  it("imports each module's manifest and route factory statically", () => {
    expect(
      uiModulesCode([
        {package: "@acme/documents", module: "Documents", directory: "/n/@acme/documents"},
        {package: "@acme/time-tracking", module: "TimeTracking", directory: "/n/@acme/time-tracking"},
      ])
    ).toBe(
      "// The packaged UI modules among the application's dependencies, found by @swimmesberger/elarion-contributions/vite.\n" +
      'import {manifest as manifest0, routes as routes0} from "@acme/documents"\n' +
      'import {manifest as manifest1, routes as routes1} from "@acme/time-tracking"\n' +
      "export const uiModules = [\n" +
      '  {package: "@acme/documents", module: "Documents", manifest: manifest0, routes: routes0},\n' +
      '  {package: "@acme/time-tracking", module: "TimeTracking", manifest: manifest1, routes: routes1},\n' +
      "]\n"
    )
  })

  it("exports an empty list when there is no module", () => {
    expect(uiModulesCode([])).toContain("export const uiModules = [\n]\n")
  })
})

describe("addTailwindSources", () => {
  const modules = [
    {package: "@acme/documents", module: "Documents", directory: "/app/node_modules/@acme/documents"},
    {package: "@acme/time-tracking", module: "TimeTracking", directory: "/app/node_modules/@acme/time-tracking"},
  ]

  it("adds each module to the sources of the stylesheet that imports Tailwind", () => {
    expect(addTailwindSources('@import "tailwindcss";\n', "/app/src/index.css", modules)).toBe(
      '@import "tailwindcss";\n' +
      "/* The packaged UI modules (@swimmesberger/elarion-contributions/vite). */\n" +
      '@source "../node_modules/@acme/documents";\n' +
      '@source "../node_modules/@acme/time-tracking";\n'
    )
  })

  it("recognises the import with options and single quotes", () => {
    expect(addTailwindSources("@import 'tailwindcss' source(none);", "/app/index.css?direct", modules)).toContain(
      '\n@source "./node_modules/@acme/documents";\n'
    )
  })

  it("leaves a stylesheet without Tailwind, and an application without modules, alone", () => {
    expect(addTailwindSources(".card { color: red }", "/app/src/card.css", modules)).toBeUndefined()
    expect(addTailwindSources('@import "tailwindcss";', "/app/src/index.css", [])).toBeUndefined()
  })
})

describe("elarionUiModules", () => {
  it("serves the virtual module and adds the sources, from the application at Vite's root", () => {
    writePackage(application, {dependencies: {"@acme/time-tracking": "^1.0.0"}})
    install("@acme/time-tracking", {elarion: {module: "TimeTracking"}})
    const plugin = elarionUiModules()
    plugin.configResolved({root: application})

    const resolved = plugin.resolveId(uiModulesId)
    expect(resolved).toBe(`\0${uiModulesId}`)
    expect(plugin.resolveId("react")).toBeUndefined()
    expect(plugin.load(resolved!)).toContain('from "@acme/time-tracking"')
    expect(plugin.load(path.join(application, "src", "main.tsx"))).toBeUndefined()

    const stylesheet = path.join(application, "src", "index.css")
    expect(plugin.transform.handler('@import "tailwindcss";', stylesheet)?.code).toContain(
      '@source "../node_modules/@acme/time-tracking";'
    )
    expect(plugin.transform.handler('@import "tailwindcss";', `${stylesheet}?raw`)).toBeUndefined()
    expect(plugin.transform.handler('import "tailwindcss"', path.join(application, "src", "main.ts"))).toBeUndefined()
  })
})
