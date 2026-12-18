import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { cv } from '../cv/cv';
import PrivacyNotice from './PrivacyNotice';

// The panel is a promise to visitors: every claim in it has to stay true of the code (see PrivacyNotice.tsx).

describe('PrivacyNotice', () => {
  // Every phrase checked below sits in plain text, away from the one <a> tag, so the markup can be searched as it is.
  const html = renderToStaticMarkup(<PrivacyNotice />);
  const text = html;

  it('is a native, closed disclosure with a "Privacy" summary (works without script, keyboard and screen reader ready)', () => {
    expect(html).toMatch(/^<details class="disclosure privacy" name="footer-panel"><summary>Privacy<\/summary>/);
    expect(html).not.toContain(' open');
  });

  it('says where questions go: Azure OpenAI, run by Microsoft, which may keep requests briefly', () => {
    expect(text).toContain('Azure OpenAI');
    expect(text).toContain('Microsoft');
    expect(text).toMatch(/may keep requests for a limited time/);
  });

  it('says the site does not use cookies, analytics or advertising', () => {
    expect(text).toMatch(/does not use cookies, analytics or advertising/);
  });

  it('says nothing about server logs (the owner chose to leave the topic out)', () => {
    expect(text).not.toMatch(/\blog(s|ged|ging)?\b/i);
    expect(text).not.toMatch(/debug/i);
  });

  it('explains why the address is used, and that it is only in memory', () => {
    expect(text).toMatch(/address is held in memory only/);
  });

  it('asks visitors not to type sensitive details', () => {
    expect(text).toMatch(/do not type sensitive personal details/);
  });

  it('gives the owner email from the CV data as a mailto link', () => {
    expect(html).toContain(`<a href="mailto:${cv.links.email}">${cv.links.email}</a>`);
  });
});
