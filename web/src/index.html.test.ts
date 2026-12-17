import { describe, expect, it } from 'vitest';
import indexHtml from '../index.html?raw';
import robots from '../public/robots.txt?raw';
import { cv } from './cv/cv';

// What a visitor, a crawler and a link preview see before (or without) the app: the head tags, the favicon,
// robots.txt and the <noscript> page. The head tags that depend on the public address (canonical, og:url) are
// added at build time from VITE_SITE_URL (hosting/siteMeta.test.ts), so none is hard-coded here.

const publicFiles = Object.keys(import.meta.glob('../public/*'));
const meta = (attr: 'name' | 'property', key: string) =>
  new RegExp(`<meta\\s+${attr}="${key}"\\s+content="([^"]*)"`).exec(indexHtml)?.[1];
const noscript = /<noscript>([\s\S]*?)<\/noscript>/.exec(indexHtml)?.[1] ?? '';

describe('link previews', () => {
  it('has a title and description, and the preview repeats them', () => {
    const description = meta('name', 'description');

    expect(description).toBeTruthy();
    expect(meta('property', 'og:description')).toBe(description);
    expect(meta('property', 'og:title')).toBeTruthy();
    expect(indexHtml).toContain('<title>Felipe Berger</title>');
    expect(meta('property', 'og:type')).toBe('website');
    expect(meta('property', 'og:site_name')).toBe('Felipe Berger');
    expect(meta('name', 'twitter:card')).toBe('summary'); // there is no preview image to make a large card
  });

  it('does not hard-code the public address (it comes from VITE_SITE_URL at build time)', () => {
    expect(indexHtml).not.toMatch(/rel="canonical"/);
    expect(indexHtml).not.toMatch(/property="og:url"/);
    expect(indexHtml).not.toMatch(/https?:\/\/felipeberger\.dev/);
  });
});

describe('favicon and robots.txt', () => {
  it('links a favicon that is shipped', () => {
    const href = /<link\s+rel="icon"\s+href="([^"]+)"/.exec(indexHtml)?.[1];

    expect(href).toBe('/favicon.svg');
    expect(publicFiles).toContain('../public/favicon.svg');
  });

  it('lets crawlers in', () => {
    expect(robots).toMatch(/^User-agent: \*$/m);
    expect(robots).toMatch(/^Allow: \/$/m);
    expect(robots).not.toMatch(/^Disallow:\s*\//m);
  });
});

describe('noscript page', () => {
  it('keeps the contact details reachable without JavaScript, the same ones as the CV page', () => {
    expect(noscript).toContain('Felipe Berger');
    expect(noscript).toContain(`href="mailto:${cv.links.email}"`);
    expect(noscript).toContain(`href="${cv.links.github}"`);
    expect(noscript).toContain(`href="${cv.links.linkedin}"`);
    expect(noscript).toMatch(/needs JavaScript/);
  });
});

describe('content security policy', () => {
  // The built site runs under script-src and style-src 'self' (hosting/staticWebAppConfig.ts): inline code would
  // be blocked in production but work in `vite dev`, so a mistake would only show after a deploy.
  it('has no inline script, inline style or event handler attribute', () => {
    expect(indexHtml).not.toMatch(/<script(?![^>]*\bsrc=)[^>]*>/);
    expect(indexHtml).not.toMatch(/<style[\s>]/);
    expect(indexHtml).not.toMatch(/\sstyle=/);
    expect(indexHtml).not.toMatch(/\son[a-z]+=/i);
  });
});
