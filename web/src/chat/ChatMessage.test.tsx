import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import ChatMessage from './ChatMessage';
import type { UiMessage } from './history';

const render = (message: UiMessage, children?: React.ReactNode) =>
  renderToStaticMarkup(<ChatMessage message={message}>{children}</ChatMessage>);

describe('speaker labels for screen readers', () => {
  it('announces the visitor as "You", visually hidden', () => {
    const html = render({ role: 'user', content: 'Hello' });

    expect(html).toContain('<span class="sr-only">You: </span>');
    expect(html).toContain('class="msg user"');
  });

  it('announces a streamed answer as an AI answer', () => {
    const html = render({ role: 'assistant', content: 'Hi', ai: true });

    expect(html).toContain('<span class="sr-only">Assistant, AI answer: </span>');
  });

  it('announces a fixed reply from the page as a plain assistant message', () => {
    const html = render({ role: 'assistant', content: "Here's Felipe's CV.", local: true, cv: true });

    expect(html).toContain('<span class="sr-only">Assistant: </span>');
  });
});

describe('the AI badge', () => {
  it('marks streamed answers only, and is hidden from screen readers (the label above says it)', () => {
    const html = render({ role: 'assistant', content: 'Hi', ai: true });

    expect(html).toContain('<span class="ai-badge" aria-hidden="true">AI</span>');
  });

  it('is absent from the visitor\'s own message and from local replies', () => {
    expect(render({ role: 'user', content: 'Hello', ai: true })).not.toContain('ai-badge');
    expect(render({ role: 'assistant', content: 'Fixed text', local: true })).not.toContain('ai-badge');
    expect(render({ role: 'assistant', content: 'Fixed text' })).not.toContain('ai-badge');
  });
});

describe('content', () => {
  it('shows "Thinking" while an answer has not started streaming, and still labels the speaker', () => {
    const html = render({ role: 'assistant', content: '', ai: true });

    expect(html).toContain('class="thinking"');
    expect(html).toContain('Thinking');
    expect(html).toContain('sr-only');
  });

  it('auto-links an email address in the text', () => {
    const html = render({ role: 'assistant', content: 'Write to a@b.com.', ai: true });

    expect(html).toContain('href="mailto:a@b.com"');
  });

  it('puts the children (the CV) after the text', () => {
    const html = render({ role: 'assistant', content: 'Here it is.', local: true, cv: true }, <article>CV BODY</article>);

    expect(html.indexOf('Here it is.')).toBeLessThan(html.indexOf('CV BODY'));
  });

  it('escapes markup in the text', () => {
    const html = render({ role: 'user', content: '<script>alert(1)</script>' });

    expect(html).not.toContain('<script>');
    expect(html).toContain('&lt;script&gt;');
  });
});
