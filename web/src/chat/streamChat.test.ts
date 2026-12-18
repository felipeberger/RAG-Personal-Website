import { afterEach, describe, expect, it, vi } from 'vitest';
import { cv } from '../cv/cv';
import { ChatError, streamChat, type ChatTurn } from './streamChat';

// ---------- helpers ----------

const turns: ChatTurn[] = [{ role: 'user', content: 'What did he build?' }];

/** A Response whose body arrives in the given pieces (strings are UTF-8 encoded; byte arrays are sent as-is). */
function sseResponse(chunks: (string | Uint8Array)[], init: ResponseInit = { status: 200 }): Response {
  const encoder = new TextEncoder();
  const stream = new ReadableStream<Uint8Array>({
    start(controller) {
      for (const chunk of chunks) controller.enqueue(typeof chunk === 'string' ? encoder.encode(chunk) : chunk);
      controller.close();
    },
  });
  return new Response(stream, init);
}

function mockFetch(response: Response | Error) {
  const fn = vi.fn(async () => {
    if (response instanceof Error) throw response;
    return response;
  });
  vi.stubGlobal('fetch', fn);
  return fn;
}

/** Runs streamChat and records what the handlers received, in order. */
async function run(signal: AbortSignal = new AbortController().signal) {
  const calls: Array<['delta', string] | ['sources', string[]]> = [];
  await streamChat(
    turns,
    {
      onDelta: (text) => calls.push(['delta', text]),
      onSources: (ids) => calls.push(['sources', ids]),
    },
    signal,
  );
  return calls;
}

const event = (name: string, data: unknown) => `event: ${name}\ndata: ${JSON.stringify(data)}\n\n`;
const DONE = event('done', {});

afterEach(() => vi.unstubAllGlobals());

// ---------- the request ----------

describe('request', () => {
  it('POSTs the conversation as JSON to /api/chat', async () => {
    const fetchMock = mockFetch(sseResponse([event('done', {})]));

    await run();

    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [url, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(url).toBe('/api/chat'); // VITE_API_URL is unset in tests
    expect(init.method).toBe('POST');
    expect(init.headers).toEqual({ 'Content-Type': 'application/json' });
    expect(JSON.parse(init.body as string)).toEqual({ messages: turns });
  });

  it('passes the abort signal to fetch', async () => {
    const fetchMock = mockFetch(sseResponse([event('done', {})]));
    const controller = new AbortController();

    await run(controller.signal);

    const [, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(init.signal).toBe(controller.signal);
  });
});

// ---------- reading the stream ----------

describe('events', () => {
  it('delivers sources and deltas in the order they arrive', async () => {
    mockFetch(
      sseResponse([event('sources', ['a', 'b']), event('delta', 'Hel'), event('delta', 'lo'), event('done', {})]),
    );

    expect(await run()).toEqual([
      ['sources', ['a', 'b']],
      ['delta', 'Hel'],
      ['delta', 'lo'],
    ]);
  });

  it('does not report "done" or unknown events to the handlers', async () => {
    mockFetch(sseResponse([event('done', {}), event('something-new', 'x'), event('delta', 'kept')]));

    expect(await run()).toEqual([['delta', 'kept']]);
  });

  it('ignores blocks with no data line', async () => {
    mockFetch(sseResponse([': comment only\n\n', 'event: delta\n\n', event('delta', 'ok'), DONE]));

    expect(await run()).toEqual([['delta', 'ok']]);
  });

  it('works when the sources handler is not provided', async () => {
    mockFetch(sseResponse([event('sources', ['a']), event('delta', 'x'), DONE]));
    const deltas: string[] = [];

    await streamChat(turns, { onDelta: (t) => deltas.push(t) }, new AbortController().signal);

    expect(deltas).toEqual(['x']);
  });

  it('handles an event split across network chunks, even in the middle of a line', async () => {
    const whole = event('delta', 'Hello there');
    mockFetch(sseResponse([whole.slice(0, 5), whole.slice(5, 19), whole.slice(19), DONE]));

    expect(await run()).toEqual([['delta', 'Hello there']]);
  });

  it('handles one chunk holding several events', async () => {
    mockFetch(sseResponse([event('delta', 'a') + event('delta', 'b') + event('delta', 'c') + DONE]));

    expect(await run()).toEqual([['delta', 'a'], ['delta', 'b'], ['delta', 'c']]);
  });

  it('handles the blank-line separator arriving in a separate chunk', async () => {
    mockFetch(sseResponse(['event: delta\ndata: "x"\n', '\n', event('delta', 'y'), DONE]));

    expect(await run()).toEqual([['delta', 'x'], ['delta', 'y']]);
  });

  it('decodes a multi-byte character split across chunks', async () => {
    const bytes = new TextEncoder().encode(event('delta', 'Café 日本語 🎉'));
    const cut = bytes.indexOf(0xc3) + 1; // between the two bytes of "é"
    mockFetch(sseResponse([bytes.slice(0, cut), bytes.slice(cut), DONE]));

    expect(await run()).toEqual([['delta', 'Café 日本語 🎉']]);
  });

  it('keeps newlines inside a text fragment (JSON-encoded) from breaking the framing', async () => {
    mockFetch(sseResponse([event('delta', 'one\n\ntwo\r\n\r\nthree'), DONE]));

    expect(await run()).toEqual([['delta', 'one\n\ntwo\r\n\r\nthree']]);
  });

  it('ignores an incomplete trailing event when the stream ends', async () => {
    mockFetch(sseResponse([event('delta', 'complete'), DONE, 'event: delta\ndata: "cut off']));

    expect(await run()).toEqual([['delta', 'complete']]);
  });

  it('joins several data lines of one event with a newline before parsing', async () => {
    // Per the SSE format, one event may span several "data:" lines; they are joined with "\n".
    mockFetch(sseResponse(['event: sources\ndata: [\ndata: "a",\ndata: "b"\ndata: ]\n\n', DONE]));

    expect(await run()).toEqual([['sources', ['a', 'b']]]);
  });

  it('joins data lines with a newline, never by gluing them together', async () => {
    // Glued together, "[1" and "2]" would read as the single number 12; with a newline between them it is invalid JSON.
    mockFetch(sseResponse(['event: sources\ndata: [1\ndata: 2]\n\n']));

    await expect(run()).rejects.toBeInstanceOf(SyntaxError);
  });
});

// ---------- a stream that stops early ----------

describe('incomplete streams', () => {
  const CUT_OFF = /cut off/i;

  it('is an error when the stream ends without a done event, after delivering what arrived', async () => {
    mockFetch(sseResponse([event('sources', ['a']), event('delta', 'Half an ans')]));
    const received: string[] = [];

    const failure = streamChat(turns, { onDelta: (t) => received.push(t) }, new AbortController().signal);

    await expect(failure).rejects.toBeInstanceOf(ChatError);
    await expect(failure).rejects.toMatchObject({ message: expect.stringMatching(CUT_OFF), status: undefined });
    expect(received).toEqual(['Half an ans']);
  });

  it('is an error for an empty stream', async () => {
    mockFetch(sseResponse([]));

    await expect(run()).rejects.toMatchObject({ message: expect.stringMatching(CUT_OFF) });
  });

  it('is an error when the last event is cut in the middle', async () => {
    mockFetch(sseResponse([event('delta', 'x'), 'event: done\ndata: {']));

    await expect(run()).rejects.toMatchObject({ message: expect.stringMatching(CUT_OFF) });
  });

  it('is fine when the done event arrives, even as the very last bytes', async () => {
    mockFetch(sseResponse([event('delta', 'whole'), 'event: done\ndata: {}\n\n']));

    expect(await run()).toEqual([['delta', 'whole']]);
  });

  it('turns a connection error while reading into the same friendly error', async () => {
    const encoder = new TextEncoder();
    let pulls = 0;
    const broken = new ReadableStream<Uint8Array>({
      // The first read delivers some text; the connection drops before the next one.
      pull(controller) {
        if (pulls++ === 0) controller.enqueue(encoder.encode(event('delta', 'partial')));
        else controller.error(new TypeError('network error'));
      },
    });
    mockFetch(new Response(broken, { status: 200 }));
    const received: string[] = [];

    const failure = streamChat(turns, { onDelta: (t) => received.push(t) }, new AbortController().signal);

    await expect(failure).rejects.toBeInstanceOf(ChatError);
    await expect(failure).rejects.toMatchObject({ message: expect.stringMatching(CUT_OFF) });
    expect(received).toEqual(['partial']);
  });

  it('rethrows the original error when the visitor cancelled while reading', async () => {
    const controller = new AbortController();
    const abortError = new DOMException('The operation was aborted.', 'AbortError');
    const stream = new ReadableStream<Uint8Array>({
      start(c) {
        c.error(abortError);
      },
    });
    mockFetch(new Response(stream, { status: 200 }));
    controller.abort();

    await expect(run(controller.signal)).rejects.toBe(abortError);
  });
});

// ---------- errors reported by the API ----------

describe('error event', () => {
  it('throws a ChatError with the message, after delivering earlier text', async () => {
    mockFetch(sseResponse([event('delta', 'partial'), event('error', 'The assistant hit a problem. Please try again.')]));
    const received: string[] = [];

    const failure = streamChat(turns, { onDelta: (t) => received.push(t) }, new AbortController().signal);

    await expect(failure).rejects.toThrow(new ChatError('The assistant hit a problem. Please try again.'));
    expect(received).toEqual(['partial']);
  });

  it('stops reading at the error event', async () => {
    mockFetch(sseResponse([event('error', 'boom'), event('delta', 'never delivered')]));
    const received: string[] = [];

    await expect(
      streamChat(turns, { onDelta: (t) => received.push(t) }, new AbortController().signal),
    ).rejects.toBeInstanceOf(ChatError);
    expect(received).toEqual([]);
  });

  it('turns a malformed payload into a rejection (the chat UI shows its generic message)', async () => {
    mockFetch(sseResponse(['event: delta\ndata: {not json\n\n']));

    const failure = run();

    await expect(failure).rejects.toBeInstanceOf(SyntaxError);
    await expect(failure).rejects.not.toBeInstanceOf(ChatError);
  });
});

// ---------- failures before the stream starts ----------

describe('HTTP status', () => {
  it.each([
    [429, /too many questions/i],
    [400, /too long|too big/i],
    [413, /too long|too big/i],
    [500, /unavailable/i],
    [502, /unavailable/i],
    [503, /unavailable/i],
    [404, /unavailable/i],
  ])('maps %i to a visitor-safe ChatError', async (status, message) => {
    mockFetch(new Response('{"error":"internal detail"}', { status }));

    const failure = run();

    await expect(failure).rejects.toBeInstanceOf(ChatError);
    await expect(failure).rejects.toMatchObject({ status, message: expect.stringMatching(message) });
  });

  it('never shows the server response body to the visitor', async () => {
    mockFetch(new Response('secret stack trace', { status: 500 }));

    await expect(run()).rejects.not.toThrow(/secret/);
  });

  it('treats a successful response with no body as unavailable', async () => {
    mockFetch(new Response(null, { status: 200 }));

    await expect(run()).rejects.toMatchObject({ message: expect.stringMatching(/unavailable/i) });
  });

  it('does not read the body of an error response as events', async () => {
    const handler = vi.fn();
    mockFetch(sseResponse([event('delta', 'should not be delivered')], { status: 502 }));

    await expect(streamChat(turns, { onDelta: handler }, new AbortController().signal)).rejects.toBeInstanceOf(ChatError);
    expect(handler).not.toHaveBeenCalled();
  });
});

describe('daily limit', () => {
  const dailyLimitBody = '{"error":"The assistant has reached its daily limit. Try again tomorrow.","code":"daily-limit"}';

  it('tells the visitor to come back tomorrow, with no email line', async () => {
    mockFetch(new Response(dailyLimitBody, { status: 503 }));

    const failure = run();

    await expect(failure).rejects.toBeInstanceOf(ChatError);
    await expect(failure).rejects.toMatchObject({
      status: 503,
      message: 'The assistant has reached its daily limit. Please try again tomorrow.',
    });
    await expect(failure).rejects.not.toMatchObject({ message: expect.stringContaining('@') });
    await expect(failure).rejects.not.toMatchObject({ message: expect.stringMatching(/unavailable/i) });
  });

  it('shows our own words, never the server\'s text', async () => {
    mockFetch(new Response('{"error":"secret internal detail","code":"daily-limit"}', { status: 503 }));

    await expect(run()).rejects.not.toThrow(/secret/);
  });

  it.each([
    ['a platform 503 with an HTML body', '<html>Service Unavailable</html>'],
    ['a 503 with another code', '{"error":"x","code":"something-else"}'],
    ['a 503 with no code', '{"error":"The assistant has reached its daily limit."}'],
    ['a 503 whose body is JSON but not an object', '"daily-limit"'],
    ['a 503 with a null body', 'null'],
    ['a 503 with an empty body', ''],
  ])('keeps the generic message, with the email, for %s', async (_name, body) => {
    mockFetch(new Response(body, { status: 503 }));

    await expect(run()).rejects.toMatchObject({
      status: 503,
      message: expect.stringMatching(/unavailable right now/i),
    });
    await expect(run()).rejects.toMatchObject({ message: expect.stringContaining(cv.links.email) });
  });

  it.each([500, 502, 429])('only a 503 can be the daily limit (not HTTP %i with the same body)', async (status) => {
    mockFetch(new Response(dailyLimitBody, { status }));

    await expect(run()).rejects.not.toMatchObject({ message: expect.stringMatching(/daily limit/i) });
  });
});

describe('network failure and cancellation', () => {
  it('reports an unreachable API as a friendly ChatError without a status', async () => {
    mockFetch(new TypeError('Failed to fetch'));

    const failure = run();

    await expect(failure).rejects.toBeInstanceOf(ChatError);
    await expect(failure).rejects.toMatchObject({ message: expect.stringMatching(/couldn't reach/i), status: undefined });
  });

  it('rethrows the original error when the visitor cancelled', async () => {
    const controller = new AbortController();
    const abortError = new DOMException('The operation was aborted.', 'AbortError');
    mockFetch(abortError);
    controller.abort();

    await expect(run(controller.signal)).rejects.toBe(abortError);
  });
});

describe('contact line', () => {
  // A dead assistant must not be a dead end: these messages point the visitor to the owner.
  it.each([500, 502, 503, 404])('adds the owner\'s email to the message for HTTP %i', async (status) => {
    mockFetch(new Response('x', { status }));

    await expect(run()).rejects.toMatchObject({ message: expect.stringContaining(cv.links.email) });
  });

  it('adds the email when the API cannot be reached, and when a 200 response has no body', async () => {
    mockFetch(new TypeError('Failed to fetch'));
    await expect(run()).rejects.toMatchObject({ message: expect.stringContaining(cv.links.email) });

    mockFetch(new Response(null, { status: 200 }));
    await expect(run()).rejects.toMatchObject({ message: expect.stringContaining(cv.links.email) });
  });

  it.each([429, 400, 413])('does not add it to the visitor-fixable message for HTTP %i', async (status) => {
    mockFetch(new Response('x', { status }));

    await expect(run()).rejects.not.toMatchObject({ message: expect.stringContaining('@') });
  });

  it('does not add it to an answer that was only cut off', async () => {
    mockFetch(sseResponse([event('delta', 'partial')]));

    await expect(run()).rejects.not.toMatchObject({ message: expect.stringContaining('@') });
  });
});

describe('ChatError', () => {
  it('is an Error carrying a message and an optional status', () => {
    const withStatus = new ChatError('nope', 429);
    const without = new ChatError('plain');

    expect(withStatus).toBeInstanceOf(Error);
    expect(withStatus.message).toBe('nope');
    expect(withStatus.status).toBe(429);
    expect(without.status).toBeUndefined();
  });
});
