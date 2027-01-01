import {spawnSync} from 'node:child_process'
import {mkdirSync, mkdtempSync, realpathSync, symlinkSync, writeFileSync} from 'node:fs'
import {createRequire, stripTypeScriptTypes} from 'node:module'
import {tmpdir} from 'node:os'
import {dirname, join} from 'node:path'

const require = createRequire(import.meta.url)

// Turns a generated file into JavaScript a test can import, the way Node runs the file itself: the types are
// stripped and nothing is transformed. It throws on a syntax error and on syntax that is more than a type.
export function toJavaScript(source: string): string {
  return stripTypeScriptTypes(source)
}

// Type-checks generated files as an ES module package under NodeNext with strict settings, plus `extraOptions`;
// returns the formatted diagnostics, so an unused @ts-expect-error is reported as well. The package's own zod is
// linked in, so a generated rpc-schemas.ts is checked against the real Zod types. It is found the way Node finds
// it, because the repository's npm workspace hoists it above the package's own folder.
export function typeCheck(files: Record<string, string>, extraOptions: Record<string, unknown> = {}): string[] {
  const dir = realpathSync(mkdtempSync(join(tmpdir(), 'elarion-rpc-typecheck-')))
  writeFileSync(join(dir, 'package.json'), JSON.stringify({type: 'module'}), 'utf-8')
  for (const [name, source] of Object.entries(files)) {
    mkdirSync(dirname(join(dir, name)), {recursive: true})
    writeFileSync(join(dir, name), source, 'utf-8')
  }
  mkdirSync(join(dir, 'node_modules'), {recursive: true})
  const zod = dirname(require.resolve('zod/package.json'))
  symlinkSync(zod, join(dir, 'node_modules', 'zod'), 'dir')

  writeFileSync(join(dir, 'tsconfig.json'), JSON.stringify({
    compilerOptions: {
      target: 'ES2022',
      module: 'NodeNext',
      moduleResolution: 'NodeNext',
      lib: ['ES2022', 'DOM', 'DOM.Iterable'],
      strict: true,
      noEmit: true,
      skipLibCheck: true,
      types: [],
      ...extraOptions,
    },
    files: Object.keys(files).filter((name) => name.endsWith('.ts') && !name.startsWith('node_modules/')),
  }), 'utf-8')

  // The compiler's command, not its API: TypeScript 7 has no stable API. A diagnostic is a line
  // `file(line,column): error TS1234: message`, and the indented lines after it belong to its message.
  const tsc = join(dirname(require.resolve('typescript/package.json')), 'bin', 'tsc')
  const run = spawnSync(process.execPath, [tsc, '-p', dir, '--pretty', 'false'], {cwd: dir, encoding: 'utf-8'})
  if (run.error !== undefined) throw run.error
  const diagnostics: string[] = []
  for (const line of run.stdout.split(/\r?\n/)) {
    if (line === '') continue
    if (/^\s/.test(line) && diagnostics.length > 0) diagnostics[diagnostics.length - 1] += `\n${line}`
    else diagnostics.push(line.replace(/^(.+?)\((\d+),\d+\): /, '$1:$2: ').replace(/^(.*?)error TS\d+: /, '$1'))
  }
  // A compiler that fails without a diagnostic must not pass for a clean result.
  if (run.status !== 0 && diagnostics.length === 0) throw new Error(`tsc exited with ${run.status}: ${run.stderr}`)
  return diagnostics
}
