import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import AiNotice from './AiNotice';

// A visitor must be told, before the first question, that the answers come from an AI model and can be wrong.

describe('AiNotice', () => {
  // React escapes an apostrophe in text as &#x27;.
  const html = renderToStaticMarkup(<AiNotice onViewCv={() => {}} />).replaceAll('&#x27;', "'");

  it('says it is an AI assistant whose answers can be wrong or incomplete', () => {
    expect(html).toContain('AI assistant');
    expect(html).toContain("Felipe's CV and project notes");
    expect(html).toContain('can be wrong or incomplete');
  });

  it('tells the visitor to check the CV or contact Felipe for anything important', () => {
    expect(html).toMatch(/check the CV or contact him/i);
  });

  it('offers a "View CV" button that is not a form submit button', () => {
    expect(html).toMatch(/<button[^>]*type="button"[^>]*>View CV<\/button>/);
  });

  it('is a single paragraph, so it reads as one sentence group to a screen reader', () => {
    expect(html.startsWith('<p ')).toBe(true);
    expect(html.match(/<p[ >]/g)).toHaveLength(1);
  });
});
