import { describe, expect, it } from 'vitest';
import { MAX_MESSAGES, toApiTurns, type UiMessage } from './history';

// What the page shows is not what the assistant should be sent. The CV shortcut answers locally ("Here's Felipe's CV.",
// "CV downloaded!"), and those exchanges are noise to the model (and an empty placeholder is rejected by the API).

const user = (content: string, extra: Partial<UiMessage> = {}): UiMessage => ({ role: 'user', content, ...extra });
const assistant = (content: string, extra: Partial<UiMessage> = {}): UiMessage => ({ role: 'assistant', content, ...extra });

describe('toApiTurns', () => {
  it('sends the conversation in order, with only the role and the content', () => {
    const turns = toApiTurns([user('q1'), assistant('a1', { ai: true }), user('q2')]);

    expect(turns).toEqual([
      { role: 'user', content: 'q1' },
      { role: 'assistant', content: 'a1' },
      { role: 'user', content: 'q2' },
    ]);
    expect(Object.keys(turns[1])).toEqual(['role', 'content']); // no ai, cv or local flags leak into the request
  });

  it('drops local-only exchanges, both the request and the local reply', () => {
    const turns = toApiTurns([
      user("Show me Felipe's CV", { local: true }),
      assistant("Here's Felipe's CV.", { local: true, cv: true }),
      user('Download CV', { local: true }),
      assistant('CV downloaded! Check your downloads folder.', { local: true }),
      user('What is his experience with Rust?'),
    ]);

    expect(turns).toEqual([{ role: 'user', content: 'What is his experience with Rust?' }]);
  });

  it('keeps a real answer that sits between local exchanges', () => {
    const turns = toApiTurns([
      user('q1'),
      assistant('a1', { ai: true }),
      user('cv please', { local: true }),
      assistant("Here's Felipe's CV.", { local: true, cv: true }),
      user('q2'),
    ]);

    expect(turns.map((t) => t.content)).toEqual(['q1', 'a1', 'q2']);
  });

  it('drops an empty placeholder and a blank message (the API rejects those)', () => {
    const turns = toApiTurns([user('q1'), assistant(''), user('  '), user('q2')]);

    expect(turns.map((t) => t.content)).toEqual(['q1', 'q2']);
  });

  it('sends at most the last MAX_MESSAGES turns, after the local ones are removed', () => {
    const many: UiMessage[] = Array.from({ length: 20 }, (_, i) => (i % 2 === 0 ? user(`q${i}`) : assistant(`a${i}`)));
    many.splice(2, 0, assistant('local', { local: true })); // must not use up a slot

    const turns = toApiTurns(many);

    expect(MAX_MESSAGES).toBe(12); // the API's limit per request
    expect(turns).toHaveLength(12);
    expect(turns.at(-1)?.content).toBe('a19');
    expect(turns[0].content).toBe('q8');
  });

  it('returns an empty list for no messages, and does not change its input', () => {
    const input = [user('q', { local: true }), assistant('a', { local: true })];
    const snapshot = structuredClone(input);

    expect(toApiTurns([])).toEqual([]);
    expect(toApiTurns(input)).toEqual([]);
    expect(input).toEqual(snapshot);
  });
});
