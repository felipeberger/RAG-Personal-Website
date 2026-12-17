import { describe, expect, it } from 'vitest';
import indexHtml from '../index.html?raw';
import styles from './styles.css?raw';

// The page must not load anything from a third-party host: a Google Fonts request tells Google the IP address of
// every visitor, and every external host has to be allowed in a Content-Security-Policy. Fonts are served from
// web/public/fonts instead (Instrument Sans, SIL Open Font License; the license text sits next to the files).

const fontFiles = Object.keys(import.meta.glob('../public/fonts/*.woff2'));

describe('fonts', () => {
  it('does not load anything from a third-party host in index.html', () => {
    expect(indexHtml).not.toMatch(/fonts\.googleapis\.com|fonts\.gstatic\.com/);
    // Tags that load something. Plain links (<a href>, such as the GitHub link in <noscript>) only navigate.
    expect(indexHtml).not.toMatch(
      /<(?:link|script|img|iframe|source|video|audio|embed|object)\b[^>]*\b(?:href|src)=["']https?:\/\/(?!localhost)/,
    );
  });

  it('does not reference an external URL in the stylesheet', () => {
    expect(styles).not.toMatch(/url\(\s*["']?https?:\/\//);
    expect(styles).not.toMatch(/@import\s+(?:url\()?["']?https?:\/\//);
  });

  it('declares the Instrument Sans faces the stylesheet uses', () => {
    expect(styles).toContain("font-family: 'Instrument Sans'");
    expect(styles).toMatch(/@font-face[^}]*url\(['"]?\/fonts\/instrument-sans-latin\.woff2/);
  });

  it('ships every font file the stylesheet points to', () => {
    const wanted = [...styles.matchAll(/url\(['"]?\/fonts\/([^'")]+)/g)].map((m) => `../public/fonts/${m[1]}`);

    expect(wanted.length).toBeGreaterThan(0);
    for (const file of wanted) expect(fontFiles, `${file} is missing`).toContain(file);
  });

  it('keeps the font license next to the font files', async () => {
    const licenses = import.meta.glob('../public/fonts/OFL.txt', { query: '?raw', import: 'default' });

    expect(Object.keys(licenses)).toEqual(['../public/fonts/OFL.txt']);
  });
});
