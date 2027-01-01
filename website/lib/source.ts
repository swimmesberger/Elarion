import { createElement } from 'react';
import { defineDocs } from 'fumadocs-mdx/macro';
import { loader } from 'fumadocs-core/source';
import { metaSchema, pageSchema } from 'fumadocs-core/source/schema';
import { icons } from 'lucide-react';
import { docsContentPath, docsContentRoute, docsImageRoute, docsRoute } from './shared';

// The MDX/JSON content lives in the repository's top-level `docs/` folder so
// it stays the single source of truth (referenced from AGENTS.md and links),
// and this website renders it. Only `.mdx` files are treated as doc pages so
// plain-markdown siblings (ADRs, READMEs) under `docs/` are left untouched.
// The bundler plugin reads this call statically: keep it a top-level `const`
// with its options inline. The site is a static export that renders every page,
// so the content is loaded upfront.
const docs = defineDocs({
  dir: '../docs',
  docs: {
    async: false,
    files: ['**/*.mdx'],
    schema: pageSchema,
  },
  meta: {
    files: ['**/*.json'],
    schema: metaSchema,
  },
});

// See https://fumadocs.dev/docs/headless/source-api for more info
export const source = loader({
  baseUrl: docsRoute,
  source: docs.toFumadocsSource(),
  // Resolve `icon:` frontmatter (e.g. `icon: BookOpen`) to a Lucide icon.
  icon(icon) {
    if (!icon) return;
    if (icon in icons) return createElement(icons[icon as keyof typeof icons]);
  },
  plugins: [],
});

export function getPageImage(page: (typeof source)['$inferPage']) {
  const segments = [...page.slugs, 'image.png'];

  return {
    segments,
    url: `${docsImageRoute}/${segments.join('/')}`,
  };
}

export function getPageMarkdownUrl(page: (typeof source)['$inferPage']) {
  const segments = [...page.slugs, 'content.md'];

  return {
    segments,
    url: `${docsContentRoute}/${segments.join('/')}`,
  };
}

export function getPageEditUrl(
  page: (typeof source)['$inferPage'],
  git: { user: string; repo: string; branch: string },
) {
  return `https://github.com/${git.user}/${git.repo}/blob/${git.branch}/${docsContentPath}/${page.path}`;
}

export async function getLLMText(page: (typeof source)['$inferPage']) {
  const processed = await page.data.getText('processed');

  return `# ${page.data.title} (${page.url})

${processed}`;
}
