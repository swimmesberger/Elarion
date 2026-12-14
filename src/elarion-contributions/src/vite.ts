// The Vite plugin that finds the packaged UI modules among the application's dependencies (ADR-0165): a dependency
// whose own package.json carries the marker `"elarion": { "module": "<name>" }`. The plugin serves the virtual module
// `virtual:elarion-ui-modules` (static imports of each module's `manifest` and `routes`) and adds each package to
// Tailwind's sources in the stylesheet that imports Tailwind, so the build holds every class a module writes.
// Composition stays at build time: nothing is loaded at run time (ADR-0032). It also keeps the modules apart (ADR-0214):
// a module's file may not import a file of another module by a relative path, nor another module's package without
// declaring it. Typed structurally: this package does not import Vite.
/// <reference types="node" />
import {existsSync, readFileSync, realpathSync} from "node:fs"
import path from "node:path"

/** The id an application imports the discovered modules from. Its types: `@swimmesberger/elarion-contributions/vite-client`. */
export const uiModulesId = "virtual:elarion-ui-modules"

const resolvedUiModulesId = `\0${uiModulesId}`

/** A packaged UI module found among the application's dependencies. */
export interface UiModulePackage {
  /** The package's name, as the application's package.json lists it. */
  readonly package: string
  /** The module's name, from the marker in the package's package.json. */
  readonly module: string
  /** The package's directory, where the application resolves it (under `node_modules`). */
  readonly directory: string
}

/**
 * The packaged UI modules among the dependencies and development dependencies of the application whose package.json
 * is the nearest one at or above `root`, sorted by package name. A dependency that is not installed is skipped. Throws
 * when a marker does not name its module, or when two packages name the same module.
 */
export function findUiModules(root: string): UiModulePackage[] {
  const applicationFile = nearestPackageJson(path.resolve(root))
  if (applicationFile === undefined) {
    return []
  }
  const application = readJson(applicationFile)
  const names = new Set([...dependencyNames(application.dependencies), ...dependencyNames(application.devDependencies)])
  const modules: UiModulePackage[] = []
  const owners = new Map<string, string>()
  for (const name of [...names].sort(compareStrings)) {
    const directory = installedDirectory(path.dirname(applicationFile), name)
    if (directory === undefined) continue
    const module = markedModule(name, readJson(path.join(directory, "package.json")))
    if (module === undefined) continue
    const owner = owners.get(module)
    if (owner !== undefined) {
      throw new Error(
        `The packages "${owner}" and "${name}" are both the UI module "${module}". A module has one UI package; ` +
        `remove one of them from the application's dependencies.`
      )
    }
    owners.set(module, name)
    modules.push({package: name, module, directory})
  }
  return modules
}

/**
 * The source of the virtual module: a static import of each module's `manifest` and `routes`, and `uiModules`, the
 * list of them in the order given. A package that does not export both is a build error.
 */
export function uiModulesCode(modules: ReadonlyArray<UiModulePackage>): string {
  const imports = modules.map(
    (module, index) =>
      `import {manifest as manifest${index}, routes as routes${index}} from ${JSON.stringify(module.package)}\n`
  )
  const entries = modules.map(
    (module, index) =>
      `  {package: ${JSON.stringify(module.package)}, module: ${JSON.stringify(module.module)}, ` +
      `manifest: manifest${index}, routes: routes${index}},\n`
  )
  return (
    "// The packaged UI modules among the application's dependencies, found by @swimmesberger/elarion-contributions/vite.\n" +
    imports.join("") +
    `export const uiModules = [\n${entries.join("")}]\n`
  )
}

const importsTailwind = /@import\s+(?:url\(\s*)?["']tailwindcss(?:\/[^"']*)?["']/

/**
 * The stylesheet with an `@source` per module appended, when the stylesheet imports Tailwind CSS (`@import
 * "tailwindcss"`) and there are modules; otherwise `undefined`. The paths are relative to the stylesheet.
 */
export function addTailwindSources(
  css: string,
  stylesheet: string,
  modules: ReadonlyArray<UiModulePackage>
): string | undefined {
  if (modules.length === 0 || !importsTailwind.test(css)) {
    return undefined
  }
  const from = path.dirname(stripQuery(stylesheet))
  const sources = modules.map((module) => {
    let relative = path.relative(from, module.directory).split(path.sep).join("/")
    if (!relative.startsWith(".")) relative = `./${relative}`
    return `@source ${JSON.stringify(relative)};\n`
  })
  return `${css}${css.endsWith("\n") ? "" : "\n"}/* The packaged UI modules (@swimmesberger/elarion-contributions/vite). */\n${sources.join("")}`
}

/** Options of {@link elarionUiModules}. */
export interface UiModulesPluginOptions {
  /**
   * Whether the build fails on an import that crosses modules: a file of one UI module importing a file of another by
   * a relative path, or importing another UI module's package that its package.json does not declare. On by default.
   */
  readonly checkImports?: boolean
}

/** Checks one import: the error message, or `undefined` when the import may stay. */
export type ImportCheck = (importer: string, source: string) => string | undefined

interface CheckedModule {
  readonly module: string
  readonly package: string
  readonly directory: string
  readonly declared: ReadonlySet<string>
}

/**
 * The import check of {@link elarionUiModules} over the modules given (ADR-0214). An importer outside every module is
 * never refused: the application composes the modules and may import any of them. Inside a module, a relative or
 * absolute import that leads into another module's folder is refused, as is an import of another module's package
 * that the importer's package.json lists in none of `dependencies`, `peerDependencies` or `devDependencies`.
 */
export function createImportCheck(modules: ReadonlyArray<UiModulePackage>): ImportCheck {
  const checked: CheckedModule[] = modules.map((module) => {
    const manifest = readJson(path.join(module.directory, "package.json"))
    return {
      module: module.module,
      package: module.package,
      directory: withSeparator(realDirectory(module.directory)),
      declared: new Set([
        ...dependencyNames(manifest.dependencies),
        ...dependencyNames(manifest.peerDependencies),
        ...dependencyNames(manifest.devDependencies),
      ]),
    }
  })
  const byPackage = new Map(checked.map((module) => [module.package, module]))
  const owner = (file: string) => checked.find((module) => file.startsWith(module.directory))

  return (importer, source) => {
    if (checked.length < 2 || importer.startsWith("\0")) return undefined
    const importerFile = path.normalize(stripQuery(importer))
    const from = owner(importerFile)
    if (from === undefined) return undefined

    const target = stripQuery(source)
    if (target.startsWith(".") || path.isAbsolute(target)) {
      const into = owner(path.normalize(path.resolve(path.dirname(importerFile), target)))
      if (into === undefined || into === from) return undefined
      return (
        `The UI module "${from.module}" imports "${source}" from ${importerFile}, a file of the UI module ` +
        `"${into.module}". A module's UI package uses another module only through its public entry: import it from ` +
        `"${into.package}" and declare that package as a dependency of "${from.package}".`
      )
    }

    const name = packageName(target)
    const into = byPackage.get(name)
    if (into === undefined || into === from || from.declared.has(name)) return undefined
    return (
      `The UI module "${from.module}" imports "${source}" in ${importerFile}, but its package.json does not declare ` +
      `"${name}" (the UI module "${into.module}"). Add it to the peerDependencies (and devDependencies) of ` +
      `"${from.package}", so the module's dependencies are written down where its users see them.`
    )
  }
}

function packageName(specifier: string): string {
  const parts = specifier.split("/")
  return specifier.startsWith("@") ? parts.slice(0, 2).join("/") : parts[0]!
}

function realDirectory(directory: string): string {
  try {
    return path.normalize(realpathSync(directory))
  } catch {
    return path.normalize(path.resolve(directory))
  }
}

function withSeparator(directory: string): string {
  return directory.endsWith(path.sep) ? directory : directory + path.sep
}

/** The plugin {@link elarionUiModules} returns: assignable to Vite's `Plugin`. */
export interface UiModulesPlugin {
  readonly name: string
  configResolved(config: { readonly root: string }): void
  resolveId(source: string, importer?: string): string | undefined
  load(id: string): string | undefined
  readonly transform: {
    readonly order: "pre"
    handler(code: string, id: string): { code: string; map: null } | undefined
  }
}

/**
 * Discovers the packaged UI modules among the application's dependencies: `import {uiModules} from
 * "virtual:elarion-ui-modules"` gives their manifests and route factories, and the stylesheet that imports Tailwind
 * CSS scans each of them. The application's own modules stay its `import.meta.glob`. Restart the dev server after
 * adding or removing a module.
 *
 * @example
 * ```ts
 * // vite.config.ts
 * import { elarionUiModules } from "@swimmesberger/elarion-contributions/vite"
 *
 * export default defineConfig({ plugins: [elarionUiModules(), react(), tailwindcss()] })
 * ```
 */
export function elarionUiModules(options: UiModulesPluginOptions = {}): UiModulesPlugin {
  let modules: UiModulePackage[] = []
  let checkImport: ImportCheck | undefined
  return {
    name: "elarion:ui-modules",
    configResolved(config) {
      modules = findUiModules(config.root)
      checkImport = options.checkImports === false ? undefined : createImportCheck(modules)
    },
    resolveId(source, importer) {
      if (source === uiModulesId) return resolvedUiModulesId
      if (checkImport !== undefined && importer !== undefined) {
        const error = checkImport(importer, source)
        if (error !== undefined) throw new Error(error)
      }
      return undefined
    },
    load(id) {
      return id === resolvedUiModulesId ? uiModulesCode(modules) : undefined
    },
    transform: {
      // Before Tailwind's own transform, which compiles the stylesheet.
      order: "pre",
      handler(code, id) {
        if (!/\.css(?:$|\?)/.test(id) || /[?&](?:raw|url|worker|sharedworker)\b/.test(id)) return undefined
        const css = addTailwindSources(code, id, modules)
        return css === undefined ? undefined : {code: css, map: null}
      },
    },
  }
}

interface PackageJson {
  readonly dependencies?: unknown
  readonly peerDependencies?: unknown
  readonly devDependencies?: unknown
  readonly elarion?: unknown
}

function markedModule(name: string, manifest: PackageJson): string | undefined {
  const marker = manifest.elarion
  if (typeof marker !== "object" || marker === null || !("module" in marker)) {
    return undefined
  }
  const module = (marker as { readonly module: unknown }).module
  if (typeof module !== "string" || module.trim() === "") {
    throw new Error(
      `The package "${name}" marks itself as an Elarion UI module, but "elarion.module" in its package.json is not ` +
      `the module's name: write "elarion": { "module": "<the module's name>" }.`
    )
  }
  return module
}

function dependencyNames(dependencies: unknown): string[] {
  return typeof dependencies === "object" && dependencies !== null ? Object.keys(dependencies) : []
}

function nearestPackageJson(directory: string): string | undefined {
  for (let current = directory; ; current = path.dirname(current)) {
    const file = path.join(current, "package.json")
    if (existsSync(file)) return file
    if (path.dirname(current) === current) return undefined
  }
}

// Where Node finds the package from the application: the nearest node_modules that holds it (a workspace hoists it).
function installedDirectory(applicationDirectory: string, name: string): string | undefined {
  for (let current = applicationDirectory; ; current = path.dirname(current)) {
    const directory = path.join(current, "node_modules", ...name.split("/"))
    if (existsSync(path.join(directory, "package.json"))) return directory
    if (path.dirname(current) === current) return undefined
  }
}

function readJson(file: string): PackageJson {
  return JSON.parse(readFileSync(file, "utf8")) as PackageJson
}

function stripQuery(id: string): string {
  const query = id.indexOf("?")
  return query === -1 ? id : id.slice(0, query)
}

// Code-unit order, so the generated module does not depend on the machine's locale.
function compareStrings(a: string, b: string): number {
  if (a < b) return -1
  if (a > b) return 1
  return 0
}
