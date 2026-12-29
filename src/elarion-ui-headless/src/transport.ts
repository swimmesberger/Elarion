/** The part of a shell's transport that says where the host is. */
export interface TransportUrls {
  readonly rpcUrl: string
  readonly httpUrl?: string
}

/**
 * What the routes of the host's HTTP endpoints are appended to, for the client a generator writes over a shell's
 * transport: `httpUrl` where the application says it, else what stands before the `/rpc` of `rpcUrl`, else its origin. An
 * empty text is the page's own origin.
 */
export function httpBaseUrl({rpcUrl, httpUrl}: TransportUrls): string {
  if (httpUrl !== undefined) return httpUrl
  const url = rpcUrl.replace(/\/+$/, "")
  if (url.endsWith("/rpc")) return url.slice(0, -"/rpc".length)
  return /^https?:\/\/[^/]+/i.exec(url)?.[0] ?? ""
}
