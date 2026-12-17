import { describe, expect, it } from 'vitest';
import { originOf } from './origin';
import { siteHeadTags } from './siteMeta';

describe('siteHeadTags', () => {
  it('adds the canonical link and og:url for the public address', () => {
    expect(siteHeadTags('https://felipeberger.dev')).toEqual([
      { tag: 'link', attrs: { rel: 'canonical', href: 'https://felipeberger.dev/' }, injectTo: 'head' },
      { tag: 'meta', attrs: { property: 'og:url', content: 'https://felipeberger.dev/' }, injectTo: 'head' },
    ]);
  });

  it('uses the origin only, whatever path or slash the variable has', () => {
    const urls = ['https://felipeberger.dev/', 'https://felipeberger.dev/cv?x=1', ' https://felipeberger.dev '];
    for (const url of urls) expect(siteHeadTags(url)[0].attrs.href).toBe('https://felipeberger.dev/');
  });

  it('leaves the tags out, instead of guessing an address, when it is not set', () => {
    expect(siteHeadTags(undefined)).toEqual([]);
    expect(siteHeadTags('')).toEqual([]);
  });

  it('refuses a bad address so a broken canonical link never ships', () => {
    expect(() => siteHeadTags('felipeberger.dev')).toThrow(/VITE_SITE_URL/);
    expect(() => siteHeadTags('http://felipeberger.dev')).toThrow(/VITE_SITE_URL.*https/);
  });
});

describe('originOf', () => {
  it('names the variable in its error, so the build log says which one to fix', () => {
    expect(() => originOf('nope', 'VITE_API_URL')).toThrow(/^VITE_API_URL /);
    expect(() => originOf('nope', 'VITE_SITE_URL')).toThrow(/^VITE_SITE_URL /);
  });

  it('is null for an unset value', () => {
    expect(originOf(undefined, 'X')).toBeNull();
    expect(originOf('  ', 'X')).toBeNull();
  });
});
