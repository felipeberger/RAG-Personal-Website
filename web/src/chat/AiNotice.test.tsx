import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import AiNotice from './AiNotice';

// A visitor must be able to find, from the first screen, that the answers come from an AI model and can be wrong.

describe('AiNotice', () => {
  // React escapes an apostrophe in text as &#x27;.
  const html = renderToStaticMarkup(<AiNotice />).replaceAll('&#x27;', "'");

  it('is a native, closed disclosure with an "AI disclosure" summary (works without script, keyboard and screen reader ready)', () => {
    expect(html).toMatch(/^<details class="disclosure ai-notice" name="footer-panel"><summary>AI disclosure<\/summary>/);
    expect(html).not.toContain(' open');
  });

  it('says it is an AI assistant whose answers can be wrong or incomplete', () => {
    expect(html).toContain('AI assistant');
    expect(html).toContain("Felipe's CV and project notes");
    expect(html).toContain('can be wrong or incomplete');
  });

  it('tells the visitor to check the CV or contact Felipe for anything important', () => {
    expect(html).toMatch(/check the CV or contact him/i);
  });
});
