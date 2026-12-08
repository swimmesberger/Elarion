import { basePath, docsRoute } from './shared';

// Docs pages that moved, by their old slug under /docs, with the route they moved to. The site is a static export
// (GitHub Pages), which has no server-side redirect, so each old slug is exported as a page that sends the browser
// on with a meta refresh and tells crawlers the new route is canonical. Remove an entry only when nothing links the
// old URL any more.
export const docsRedirects: Readonly<Record<string, string>> = {
  // The JSON-RPC page became the operation wire (ADR-0161, ADR-0169).
  'capabilities/transports/json-rpc': `${docsRoute}/capabilities/transports/operations/`,
};

/** The route an old docs slug moved to, or undefined when the slug never moved. */
export function docsRedirectFor(slug: readonly string[] | undefined): string | undefined {
  if (!slug || slug.length === 0) return undefined;
  return docsRedirects[slug.join('/')];
}

/** The old slugs as static params of the docs catch-all route. */
export function docsRedirectParams(): { slug: string[] }[] {
  return Object.keys(docsRedirects).map((slug) => ({ slug: slug.split('/') }));
}

/** The target with the deployment's base path, for a URL that Next does not prefix itself (a meta refresh). */
export function withBasePath(route: string): string {
  return `${basePath}${route}`;
}
