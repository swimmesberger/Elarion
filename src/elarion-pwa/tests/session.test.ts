import { describe, expect, it } from 'vitest'
import {
  createSessionRenewal,
  DEFAULT_SESSION_RENEWAL_GUARD_MS,
  DEFAULT_SESSION_RENEWAL_STORAGE_KEY,
  isSessionExpired,
  type ReloadGuardStorage,
  type SessionRenewalOptions,
} from '../src/index.js'

// An authenticating proxy renews its session only on a full page load. Behind it, an installed app meets the expiry
// on an API call or the client-events stream — a 401, or a login redirect a fetch cannot follow — and a single reload
// lets the proxy renew the session.

const NOW = 10_000_000

class MemoryStorage implements ReloadGuardStorage {
  readonly items = new Map<string, string>()
  getItem(key: string): string | null {
    return this.items.get(key) ?? null
  }
  setItem(key: string, value: string): void {
    this.items.set(key, value)
  }
}

function opaqueRedirect(): Response {
  // The fetch spec's filtered response for redirect: 'manual' — status 0, type 'opaqueredirect'.
  return { status: 0, type: 'opaqueredirect', ok: false } as unknown as Response
}

interface Harness {
  reloads: number
  signedOut: number
  calls: Array<{ input: string | URL | Request; init?: RequestInit }>
  storage: MemoryStorage
  clock: { now: number }
  session: ReturnType<typeof createSessionRenewal>
}

function harness(answer: () => Response | Promise<Response>, overrides: Partial<SessionRenewalOptions> = {}): Harness {
  const h = {
    reloads: 0,
    signedOut: 0,
    calls: [] as Harness['calls'],
    storage: new MemoryStorage(),
    clock: { now: NOW },
  }
  const session = createSessionRenewal({
    storage: h.storage,
    now: () => h.clock.now,
    reload: () => {
      h.reloads += 1
    },
    onSignedOut: () => {
      h.signedOut += 1
    },
    fetch: async (input, init) => {
      h.calls.push({ input, init })
      return answer()
    },
    ...overrides,
  })
  return { ...h, session, get reloads() { return h.reloads }, get signedOut() { return h.signedOut } }
}

/** Resolves when `promise` settles within a few macrotasks, else reports it as pending. */
async function settled<T>(promise: Promise<T>): Promise<{ value: T } | 'pending'> {
  return Promise.race([promise.then((value) => ({ value })), new Promise<'pending'>((r) => setTimeout(() => r('pending'), 10))])
}

async function flush(): Promise<void> {
  await new Promise((resolve) => setTimeout(resolve, 0))
}

describe('isSessionExpired', () => {
  it('treats a 401 and a redirect as an expired session, anything else as an answer', () => {
    expect(isSessionExpired(new Response(null, { status: 401 }))).toBe(true)
    expect(isSessionExpired(opaqueRedirect())).toBe(true)
    expect(isSessionExpired(new Response('{}', { status: 200 }))).toBe(false)
    expect(isSessionExpired(new Response(null, { status: 403 }))).toBe(false)
    expect(isSessionExpired(new Response(null, { status: 502 }))).toBe(false)
  })
})

describe('fetch', () => {
  it('marks API calls as XHR/JSON and does not follow redirects, keeping what the call set', async () => {
    const h = harness(() => new Response('{}', { status: 200 }))

    await h.session.fetch('/rpc', { method: 'POST', headers: { 'Content-Type': 'application/json', Accept: 'application/x' } })

    const init = h.calls[0].init!
    const headers = new Headers(init.headers)
    expect(headers.get('X-Requested-With')).toBe('XMLHttpRequest')
    expect(headers.get('Accept')).toBe('application/x')
    expect(headers.get('Content-Type')).toBe('application/json')
    expect(init.redirect).toBe('manual')
    expect(init.method).toBe('POST')

    await h.session.fetch('/rpc', { redirect: 'follow' })
    expect(h.calls[1].init!.redirect).toBe('follow')
    expect(new Headers(h.calls[1].init!.headers).get('Accept')).toBe('application/json')
  })

  it('passes an ordinary answer through without reloading', async () => {
    const h = harness(() => new Response(null, { status: 403 }))

    const result = await settled(h.session.fetch('/rpc'))

    expect(result).not.toBe('pending')
    expect(h.reloads).toBe(0)
  })

  it('reloads once on a 401 and never settles, so the page goes away without showing an error', async () => {
    const h = harness(() => new Response(null, { status: 401 }))

    const first = await settled(h.session.fetch('/rpc'))
    const second = await settled(h.session.fetch('/rpc'))

    expect(first).toBe('pending')
    expect(second).toBe('pending')
    expect(h.reloads).toBe(1)
    expect(h.storage.getItem(DEFAULT_SESSION_RENEWAL_STORAGE_KEY)).toBe(String(NOW))
  })

  it('reloads on a login redirect a proxy sends despite the headers', async () => {
    const h = harness(opaqueRedirect)

    expect(await settled(h.session.fetch('/rpc'))).toBe('pending')
    expect(h.reloads).toBe(1)
  })

  it('does not reload again right after a renewal reload — it reports signed out and passes the 401 through', async () => {
    const h = harness(() => new Response(null, { status: 401 }))
    h.storage.setItem(DEFAULT_SESSION_RENEWAL_STORAGE_KEY, String(NOW - DEFAULT_SESSION_RENEWAL_GUARD_MS + 1))

    const result = await settled(h.session.fetch('/rpc'))

    expect(result).not.toBe('pending')
    expect((result as { value: Response }).value.status).toBe(401)
    expect(h.reloads).toBe(0)
    expect(h.signedOut).toBe(1)
  })

  it('reloads again once the guard window has passed', async () => {
    const h = harness(() => new Response(null, { status: 401 }))
    h.storage.setItem(DEFAULT_SESSION_RENEWAL_STORAGE_KEY, String(NOW - DEFAULT_SESSION_RENEWAL_GUARD_MS))

    expect(await settled(h.session.fetch('/rpc'))).toBe('pending')
    expect(h.reloads).toBe(1)
  })

  it('never reloads without guard storage, which could not stop a loop', async () => {
    const h = harness(() => new Response(null, { status: 401 }), { storage: null })

    expect(await settled(h.session.fetch('/rpc'))).not.toBe('pending')
    expect(h.reloads).toBe(0)
    expect(h.signedOut).toBe(1)
  })

  it('treats storage that throws like no storage', async () => {
    const h = harness(() => new Response(null, { status: 401 }), {
      storage: {
        getItem: () => {
          throw new Error('blocked')
        },
        setItem: () => undefined,
      },
    })

    expect(await settled(h.session.fetch('/rpc'))).not.toBe('pending')
    expect(h.reloads).toBe(0)
  })
})

describe('fetch for the client-events stream', () => {
  it('keeps the stream\'s Accept, and renews when the stream is answered with a 401', async () => {
    const h = harness(() => new Response(null, { status: 401 }))

    // What the generated client-events client sends.
    const stream = h.session.fetch('/events?subscriptions=x', { headers: { Accept: 'text/event-stream' }, cache: 'no-store' })

    expect(await settled(stream)).toBe('pending')
    const init = h.calls[0].init!
    expect(new Headers(init.headers).get('Accept')).toBe('text/event-stream')
    expect(new Headers(init.headers).get('X-Requested-With')).toBe('XMLHttpRequest')
    expect(init.redirect).toBe('manual')
    expect(h.reloads).toBe(1)
  })

  it('passes an open stream through', async () => {
    const h = harness(() => new Response('', { status: 200, headers: { 'Content-Type': 'text/event-stream' } }))

    const answer = await settled(h.session.fetch('/events', { headers: { Accept: 'text/event-stream' } }))

    expect(answer).not.toBe('pending')
    expect(h.reloads).toBe(0)
  })
})
