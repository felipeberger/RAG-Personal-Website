import { describe, expect, it } from 'vitest';
import { cv } from './cv';

// The CV page is hand-written, while the chat answers from data/*-chunks.json. These tests keep the two from
// drifting apart: whatever the page shows about an employer, school or certification, the chat must also know,
// so a visitor never sees something on the CV that the assistant says it has no information about.

interface Chunk {
  id: string;
  title: string;
  org: string | null;
  period: string | null;
  text: string;
}

const files = import.meta.glob<Chunk[]>('../../../data/*-chunks.json', { eager: true, import: 'default' });
const chunks = Object.values(files).flat();

const normalise = (s: string) => s.replace(/[\u2018\u2019]/g, "'").toLowerCase();
const haystack = (c: Chunk) => normalise([c.title, c.org ?? '', c.period ?? '', c.text].join(' '));

// The page says "Self-employed"; the chunks call the same role "freelance".
const ALIASES: Record<string, string> = { 'self-employed': 'freelance' };

/** The organisation as the chunks would name it: the part before the first comma, lower-cased. */
const organisation = (org: string) => {
  const first = normalise(org.split(',')[0].trim());
  return ALIASES[first] ?? first;
};

const years = (period: string) => period.match(/\b(?:19|20)\d{2}\b/g) ?? [];

const entries = [
  ...cv.experience.flatMap((group) => group.roles.map((r) => ({ label: `${r.title}, ${r.org}`, org: r.org, period: r.period }))),
  ...cv.education.map((e) => ({ label: `${e.title}, ${e.org}`, org: e.org, period: e.period })),
  ...cv.certifications.map((c) => ({ label: `${c.title}, ${c.org}`, org: c.org, period: c.period })),
];

describe('the chunk files', () => {
  it('are loaded, so the checks below are not vacuous', () => {
    expect(chunks.length).toBeGreaterThan(50);
  });
});

describe.each(entries)('CV entry "$label"', ({ org, period }) => {
  const matching = chunks.filter((c) => haystack(c).includes(organisation(org)));

  it('has its organisation in at least one chunk', () => {
    expect(matching.length, `no chunk mentions "${organisation(org)}"`).toBeGreaterThan(0);
  });

  it('has every year of its period in those chunks', () => {
    const text = matching.map(haystack).join(' ');

    for (const year of years(period)) {
      expect(text, `no chunk about "${organisation(org)}" mentions ${year}`).toContain(year);
    }
  });
});

describe('contact details', () => {
  const all = chunks.map(haystack).join(' ');

  it.each([
    ['email', cv.links.email],
    ['GitHub', cv.links.github.replace(/^https?:\/\//, '')],
    ['LinkedIn', cv.links.linkedin.replace(/^https?:\/\//, '')],
  ])('%s on the page is in a chunk', (_name, value) => {
    expect(all).toContain(normalise(value));
  });
});
