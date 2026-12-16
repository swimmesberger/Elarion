import {mkdirSync, mkdtempSync, symlinkSync, writeFileSync} from 'node:fs'
import {createRequire} from 'node:module'
import {tmpdir} from 'node:os'
import {dirname, join} from 'node:path'
import ts from 'typescript'
import {expect} from 'vitest'

// Type-checks generated files as an ES module package under NodeNext with strict settings, plus `extraOptions`;
// returns the formatted diagnostics, so an unused @ts-expect-error is reported as well. The package's own zod is
// linked in, so a generated rpc-schemas.ts is checked against the real Zod types. It is found the way Node finds
// it, because the repository's npm workspace hoists it above the package's own folder.
export function typeCheck(files: Record<string, string>, extraOptions: Record<string, unknown> = {}): string[] {
  const dir = mkdtempSync(join(tmpdir(), 'elarion-rpc-typecheck-'))
  writeFileSync(join(dir, 'package.json'), JSON.stringify({type: 'module'}), 'utf-8')
  for (const [name, source] of Object.entries(files)) {
    mkdirSync(dirname(join(dir, name)), {recursive: true})
    writeFileSync(join(dir, name), source, 'utf-8')
  }
  mkdirSync(join(dir, 'node_modules'), {recursive: true})
  const zod = dirname(createRequire(import.meta.url).resolve('zod/package.json'))
  symlinkSync(zod, join(dir, 'node_modules', 'zod'), 'dir')

  const {options, errors} = ts.convertCompilerOptionsFromJson({
    target: 'ES2022',
    module: 'NodeNext',
    moduleResolution: 'NodeNext',
    lib: ['ES2022', 'DOM', 'DOM.Iterable'],
    strict: true,
    noEmit: true,
    skipLibCheck: true,
    types: [],
    ...extraOptions,
  }, dir)
  expect(errors).toEqual([])
  const roots = Object.keys(files).filter((name) => name.endsWith('.ts') && !name.startsWith('node_modules/'))
  const program = ts.createProgram(roots.map((name) => join(dir, name)), options)
  return ts.getPreEmitDiagnostics(program).map((diagnostic) => {
    const message = ts.flattenDiagnosticMessageText(diagnostic.messageText, '\n')
    if (diagnostic.file === undefined || diagnostic.start === undefined) return message
    const {line} = diagnostic.file.getLineAndCharacterOfPosition(diagnostic.start)
    return `${diagnostic.file.fileName.slice(dir.length + 1)}:${line + 1}: ${message}`
  })
}
