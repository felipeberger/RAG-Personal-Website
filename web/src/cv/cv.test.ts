import { describe, expect, it } from 'vitest';
import { cv } from './cv';

// Basic sanity checks for the hand-written CV page data, so a typo or a half-finished edit is caught before it
// reaches the page and the generated PDF. (The chat answers come from data/*.json, not from this file.)

const nonEmpty = (value: string) => value.trim().length > 0;
const hasYear = (period: string) => /\b(19|20)\d{2}\b/.test(period);

const allRoles = cv.experience.flatMap((group) => group.roles);

describe('header', () => {
  it('has a name, headline, location and summary', () => {
    for (const value of [cv.name, cv.headline, cv.location, cv.summary]) expect(nonEmpty(value)).toBe(true);
  });

  it.each([
    ['github', cv.links.github, 'github.com'],
    ['linkedin', cv.links.linkedin, 'linkedin.com'],
  ])('has a working-looking %s link', (_name, link, host) => {
    const url = new URL(link);

    expect(url.protocol).toBe('https:');
    expect(url.hostname.replace(/^www\./, '')).toBe(host);
    expect(url.pathname.replace(/\//g, '')).not.toBe('');
  });

  it('has a working-looking email address', () => {
    expect(cv.links.email).toMatch(/^[^@\s]+@[^@\s]+\.[a-z]{2,}$/i);
  });
});

describe('experience', () => {
  it('has at least one group, each with a heading and roles', () => {
    expect(cv.experience.length).toBeGreaterThan(0);
    for (const group of cv.experience) {
      expect(nonEmpty(group.heading)).toBe(true);
      expect(group.roles.length).toBeGreaterThan(0);
    }
  });

  it('gives every role a title, organisation, period and at least one bullet', () => {
    for (const role of allRoles) {
      const label = `${role.title} @ ${role.org}`;
      expect(nonEmpty(role.title), label).toBe(true);
      expect(nonEmpty(role.org), label).toBe(true);
      expect(hasYear(role.period), `${label}: period "${role.period}" has no year`).toBe(true);
      expect(role.bullets.length, label).toBeGreaterThan(0);
    }
  });

  it('has no empty or padded bullets', () => {
    for (const role of allRoles) {
      for (const bullet of role.bullets) {
        expect(nonEmpty(bullet), `${role.title}: empty bullet`).toBe(true);
        expect(bullet, `${role.title}: padded bullet`).toBe(bullet.trim());
      }
    }
  });

  it('has no duplicated role', () => {
    const keys = allRoles.map((r) => `${r.title}|${r.org}|${r.period}`);

    expect(new Set(keys).size).toBe(keys.length);
  });
});

describe('education, certifications, skills and languages', () => {
  it.each([
    ['education', cv.education],
    ['certifications', cv.certifications],
  ])('%s entries have a title, organisation and a period with a year', (_name, entries) => {
    expect(entries.length).toBeGreaterThan(0);
    for (const entry of entries) {
      expect(nonEmpty(entry.title)).toBe(true);
      expect(nonEmpty(entry.org)).toBe(true);
      expect(hasYear(entry.period), `${entry.title}: "${entry.period}"`).toBe(true);
    }
  });

  it('lists skills under labelled groups, without blank or repeated items', () => {
    expect(cv.skills.length).toBeGreaterThan(0);
    for (const group of cv.skills) {
      expect(nonEmpty(group.label)).toBe(true);
      expect(group.items.length).toBeGreaterThan(0);
      expect(group.items.every(nonEmpty)).toBe(true);
      expect(new Set(group.items).size, `${group.label} repeats an item`).toBe(group.items.length);
    }
  });

  it('states the languages', () => {
    expect(nonEmpty(cv.languages)).toBe(true);
  });
});
