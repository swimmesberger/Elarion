import { getPageEditUrl, getPageImage, getPageMarkdownUrl, source } from '@/lib/source';
import {
  DocsBody,
  DocsDescription,
  DocsPage,
  DocsTitle,
  MarkdownCopyButton,
  ViewOptionsPopover,
} from 'fumadocs-ui/layouts/docs/page';
import { notFound } from 'next/navigation';
import { getMDXComponents } from '@/components/mdx';
import type { Metadata } from 'next';
import { createRelativeLink } from 'fumadocs-ui/mdx';
import { gitConfig } from '@/lib/shared';
import { docsRedirectFor, docsRedirectParams, withBasePath } from '@/lib/redirects';
import Link from 'next/link';

export default async function Page(props: PageProps<'/docs/[[...slug]]'>) {
  const params = await props.params;
  const moved = docsRedirectFor(params.slug);
  if (moved) return <MovedPage to={moved} />;

  const page = source.getPage(params.slug);
  if (!page) notFound();

  const MDX = page.data.body;
  const markdownUrl = getPageMarkdownUrl(page).url;

  return (
    <DocsPage toc={page.data.toc} full={page.data.full}>
      <DocsTitle>{page.data.title}</DocsTitle>
      <DocsDescription className="mb-0">{page.data.description}</DocsDescription>
      <div className="flex flex-row gap-2 items-center border-b pb-6">
        <MarkdownCopyButton markdownUrl={markdownUrl} />
        <ViewOptionsPopover markdownUrl={markdownUrl} githubUrl={getPageEditUrl(page, gitConfig)} />
      </div>
      <DocsBody>
        <MDX
          components={getMDXComponents({
            // this allows you to link to other pages with relative file paths
            a: createRelativeLink(source, page),
          })}
        />
      </DocsBody>
    </DocsPage>
  );
}

// A page that moved: the static export has no server-side redirect, so the old route sends the browser on with a meta
// refresh (React hoists the element into the head) and keeps a plain link for a client that ignores it.
function MovedPage({ to }: { to: string }) {
  return (
    <DocsPage>
      <meta httpEquiv="refresh" content={`0; url=${withBasePath(to)}`} />
      <DocsTitle>This page moved</DocsTitle>
      <DocsBody>
        <p>
          It is now at <Link href={to}>{to}</Link>.
        </p>
      </DocsBody>
    </DocsPage>
  );
}

export async function generateStaticParams() {
  return [...source.generateParams(), ...docsRedirectParams()];
}

export async function generateMetadata(props: PageProps<'/docs/[[...slug]]'>): Promise<Metadata> {
  const params = await props.params;
  const moved = docsRedirectFor(params.slug);
  if (moved) return { title: 'This page moved', alternates: { canonical: moved }, robots: { index: false } };

  const page = source.getPage(params.slug);
  if (!page) notFound();

  return {
    title: page.data.title,
    description: page.data.description,
    alternates: { canonical: page.url },
    openGraph: {
      images: getPageImage(page).url,
    },
  };
}
