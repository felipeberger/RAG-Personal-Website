import { describe, expect, it } from 'vitest';
import styles from './styles.css?raw';

// Guards the accessibility properties of the stylesheet with real numbers (WCAG 2.2 contrast), so a colour tweak
// that makes text or the composer hard to see fails here instead of in front of a visitor.

function variables(): Record<string, string> {
  const root = /:root\s*\{([^}]*)\}/.exec(styles)?.[1] ?? '';
  return Object.fromEntries([...root.matchAll(/--([\w-]+):\s*(#[0-9a-fA-F]{6})\b/g)].map((m) => [m[1], m[2]]));
}

const channel = (v: number) => {
  const s = v / 255;
  return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
};
const luminance = (hex: string) => {
  const n = parseInt(hex.slice(1), 16);
  return 0.2126 * channel((n >> 16) & 255) + 0.7152 * channel((n >> 8) & 255) + 0.0722 * channel(n & 255);
};
export function contrast(a: string, b: string): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
}

const rule = (selector: string) =>
  new RegExp(`(?:^|\\n)${selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}\\s*\\{([^}]*)\\}`).exec(styles)?.[1] ?? '';

const v = variables();

describe('colour tokens', () => {
  it('are all found (so the checks below are not vacuous)', () => {
    for (const name of ['bg', 'surface', 'surface-2', 'ink', 'muted', 'accent', 'accent-ink', 'error', 'rule']) {
      expect(v[name], `--${name}`).toBeDefined();
    }
  });

  it.each([
    ['ink', 'bg'],
    ['ink', 'surface'],
    ['ink', 'surface-2'],
    ['muted', 'bg'],
    ['muted', 'surface'],
    ['muted', 'surface-2'],
    ['accent', 'bg'],
    ['accent', 'surface'],
    ['accent-ink', 'accent'],
    ['error', 'bg'],
  ])('text --%s on --%s has at least 4.5:1 contrast (WCAG AA)', (fg, bg) => {
    expect(contrast(v[fg], v[bg])).toBeGreaterThanOrEqual(4.5);
  });
});

describe('the composer', () => {
  it('has a border that stands out from the page and from its own fill (3:1, WCAG 1.4.11)', () => {
    const border = /border:\s*1px solid var\(--([\w-]+)\)/.exec(rule('.composer'))?.[1];

    expect(border, 'the composer border must use a colour token').toBeDefined();
    expect(contrast(v[border!], v.bg)).toBeGreaterThanOrEqual(3);
    expect(contrast(v[border!], v.surface)).toBeGreaterThanOrEqual(3);
  });

  it('shows a visible focus ring while the text box has focus (the text box itself has no outline)', () => {
    expect(rule('.composer textarea')).toMatch(/outline:\s*0/);
    const focus = rule('.composer:focus-within');

    expect(focus).toMatch(/outline:\s*3px solid var\(--accent\)/);
    expect(contrast(v.accent, v.bg)).toBeGreaterThanOrEqual(3);
  });
});

describe('the footer disclosures and the AI badge', () => {
  it('keep readable text colours', () => {
    expect(rule('.disclosure')).toMatch(/color:\s*var\(--muted\)/);
    expect(rule('.ai-badge')).toMatch(/color:\s*var\(--muted\)/);
  });
});

describe('motion', () => {
  it('has no staged CV reveal and no permanent will-change', () => {
    expect(styles).not.toMatch(/\.cv-section/);
    expect(styles).not.toMatch(/will-change/);
  });

  it('turns off remaining transitions for visitors who ask for reduced motion', () => {
    const reduced = /@media \(prefers-reduced-motion: reduce\)\s*\{([\s\S]*?)\n\}/.exec(styles)?.[1] ?? '';

    expect(reduced).toMatch(/transition:\s*none/);
  });
});
