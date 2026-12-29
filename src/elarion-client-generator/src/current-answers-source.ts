/**
 * What the generated clients of one page tell each other (spec 0150, FR-011): after a command, a client event and a
 * (re)connect of the events client, a query asks for an answer that holds every change so far. The server may keep
 * results in the memory of each node, and the node that answers next may not have heard of the change yet.
 *
 * A page has one RPC client per packaged module and an events client that imports none of them, so the time is one
 * value of the page and not of a generated file. The question is the cache mode of `fetch`, which adds
 * `Cache-Control: max-age=0` after the CORS check: the header set by hand would need a preflight. `no-cache` and not
 * `reload`, which Cloudflare Workers refuse.
 */
export function currentAnswersLines(part: 'ask' | 'both'): string[] {
  return [
    '// After a command, a client event or a (re)connect, queries ask the server for a current answer for a moment: a node',
    '// that keeps results in memory then makes sure that it has heard of every change. One value for all generated',
    '// clients of the page, because the one that is told is often not the one that queries.',
    'const CURRENT_ANSWERS_MS = 5_000',
    "const currentAnswersUntil = Symbol.for('elarion.currentAnswersUntil')",
    'const sharedByClients = globalThis as unknown as Record<symbol, number | undefined>',
    '',
    'function askForCurrentAnswers(): void {',
    '  sharedByClients[currentAnswersUntil] = Date.now() + CURRENT_ANSWERS_MS',
    '}',
    '',
    ...(part === 'both'
      ? [
        '// The cache mode of a query, or nothing: fetch then sends `Cache-Control: max-age=0`, without a CORS preflight.',
        "function currentAnswerInit(readOnly: boolean): { cache?: 'no-cache' } {",
        '  const left = (sharedByClients[currentAnswersUntil] ?? 0) - Date.now()',
        "  return readOnly && left > 0 && left <= CURRENT_ANSWERS_MS ? { cache: 'no-cache' } : {}",
        '}',
        '',
      ]
      : []),
  ]
}
