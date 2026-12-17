import { originOf } from './origin';

/** A tag in the shape Vite's `transformIndexHtml` hook accepts. */
export interface HeadTag {
  tag: 'link' | 'meta';
  attrs: Record<string, string>;
  injectTo: 'head';
}

/**
 * The head tags that depend on the site's public address, taken from VITE_SITE_URL at build time so the domain is
 * written down once, outside the code: the canonical link and og:url. Everything that does not depend on the address
 * (title, description, og:title, the icon) is plain markup in index.html. With no address set the tags are left out
 * rather than guessed. Build tooling only: nothing in the app imports this file.
 */
export function siteHeadTags(siteUrl: string | undefined): HeadTag[] {
  const origin = originOf(siteUrl, 'VITE_SITE_URL');
  if (!origin) return [];
  const home = `${origin}/`;
  return [
    { tag: 'link', attrs: { rel: 'canonical', href: home }, injectTo: 'head' },
    { tag: 'meta', attrs: { property: 'og:url', content: home }, injectTo: 'head' },
  ];
}
