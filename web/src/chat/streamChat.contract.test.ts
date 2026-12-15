import { afterEach, describe, expect, it, vi } from 'vitest';
import sampleText from '../../../tests/shared/chat-stream.sample.txt?raw';
import { streamChat } from './streamChat';

// The exact bytes the API sends for a fixed question. The .NET test Chat_ResponseIsByteForByteTheSharedWireFormatSample
// asserts the real API produces this file, and these tests assert the real client understands it. Change the wire
// format on one side only and one of the two fails.
const sample = new TextEncoder().encode(sampleText);

afterEach(() => vi.unstubAllGlobals());

function respondWith(chunks: Uint8Array[]) {
  const stream = new ReadableStream<Uint8Array>({
    start(controller) {
      for (const chunk of chunks) controller.enqueue(chunk);
      controller.close();
    },
  });
  vi.stubGlobal('fetch', vi.fn(async () => new Response(stream, { status: 200 })));
}

async function read() {
  const events: Array<['sources', string[]] | ['delta', string]> = [];
  await streamChat(
    [{ role: 'user', content: 'hello' }],
    { onSources: (ids) => events.push(['sources', ids]), onDelta: (t) => events.push(['delta', t]) },
    new AbortController().signal,
  );
  return events;
}

const expected = [
  ['sources', ['c0', 'c1', 'c2', 'c3', 'c7']],
  ['delta', 'Hel'],
  ['delta', 'lo\n\nworld'], // a blank line inside the text is JSON-escaped, so it cannot end the event
  ['delta', ' – café'],
];

describe('the API wire format sample', () => {
  it('is what the sample file says it is (guards against an accidental edit or line-ending conversion)', () => {
    expect(sampleText).not.toContain('\r');
    expect(sampleText.startsWith('event: sources\n')).toBe(true);
    expect(sampleText.endsWith('event: done\ndata: {}\n\n')).toBe(true);
  });

  it('is understood by the chat client when it arrives in one piece', async () => {
    respondWith([sample]);

    expect(await read()).toEqual(expected);
  });

  it('is understood when it arrives one byte at a time', async () => {
    respondWith(Array.from(sample, (byte) => new Uint8Array([byte])));

    expect(await read()).toEqual(expected);
  });

  it('is understood when it is cut into pieces at every possible position', async () => {
    for (let cut = 1; cut < sample.length; cut++) {
      respondWith([sample.slice(0, cut), sample.slice(cut)]);

      expect(await read(), `cut at byte ${cut}`).toEqual(expected);
    }
  });
});
