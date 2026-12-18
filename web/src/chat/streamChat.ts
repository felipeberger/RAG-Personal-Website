import { cv } from '../cv/cv';

export type Role = 'user' | 'assistant';

export interface ChatTurn {
  role: Role;
  content: string;
}

export interface StreamHandlers {
  onDelta: (text: string) => void;
  onSources?: (ids: string[]) => void;
}

/** An error whose message is safe to show to the visitor as-is. */
export class ChatError extends Error {
  constructor(
    message: string,
    public readonly status?: number,
  ) {
    super(message);
  }
}

// Empty in dev (Vite proxies /api). Set VITE_API_URL at build time for production.
const API_URL: string = import.meta.env.VITE_API_URL ?? '';

// When the assistant is down the visitor can still reach the owner. Only the messages the visitor cannot fix
// themselves get this line (not "too many questions" or "message too long").
const CONTACT = ` If it keeps failing, email ${cv.links.email}.`;
const CUT_OFF = 'The answer was cut off. Try again.';
// The API's 503 when the day's question allowance is used up carries {"code":"daily-limit"} (api/Program.cs). Waiting
// is the only fix, so this message says when to come back and has no "email me" line.
const DAILY_LIMIT_CODE = 'daily-limit';
const DAILY_LIMIT = 'The assistant has reached its daily limit. Please try again tomorrow.';

/** True when an error response is the API's "daily limit" answer. Any other body, or none, is not. */
async function isDailyLimit(res: Response): Promise<boolean> {
  try {
    const body: unknown = await res.json();
    return typeof body === 'object' && body !== null && (body as { code?: unknown }).code === DAILY_LIMIT_CODE;
  } catch {
    return false;
  }
}

/**
 * POSTs the conversation and reads the Server-Sent Events response.
 * EventSource can't be used here because it only supports GET.
 * Events: sources (chunk ids), delta (text fragment), done, error.
 */
export async function streamChat(
  messages: ChatTurn[],
  handlers: StreamHandlers,
  signal: AbortSignal,
): Promise<void> {
  let res: Response;
  try {
    res = await fetch(`${API_URL}/api/chat`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ messages }),
      signal,
    });
  } catch (e) {
    if (signal.aborted) throw e;
    throw new ChatError(`Couldn't reach the assistant. Check your connection and try again.${CONTACT}`);
  }

  if (res.status === 429) {
    throw new ChatError('Too many questions in a short time. Wait a minute and try again.', 429);
  }
  if (res.status === 400 || res.status === 413) {
    throw new ChatError('That message was too long or the conversation got too big. Start a new chat.', res.status);
  }
  if (res.status === 503 && (await isDailyLimit(res))) {
    throw new ChatError(DAILY_LIMIT, 503);
  }
  if (!res.ok || !res.body) {
    throw new ChatError(`The assistant is unavailable right now. Try again shortly.${CONTACT}`, res.status);
  }

  const reader = res.body.getReader();
  const decoder = new TextDecoder();
  let buffer = '';
  let finished = false;

  while (true) {
    let chunk: ReadableStreamReadResult<Uint8Array>;
    try {
      chunk = await reader.read();
    } catch (e) {
      // The connection dropped part-way through the answer (unless the visitor pressed Stop).
      if (signal.aborted) throw e;
      throw new ChatError(CUT_OFF);
    }
    if (chunk.done) break;
    buffer += decoder.decode(chunk.value, { stream: true });

    // Events are separated by a blank line.
    let boundary: number;
    while ((boundary = buffer.indexOf('\n\n')) !== -1) {
      const raw = buffer.slice(0, boundary);
      buffer = buffer.slice(boundary + 2);
      if (dispatch(raw, handlers) === 'done') finished = true;
    }
  }

  // The API always ends an answer with a "done" event. Without it the text on screen may be incomplete.
  if (!finished) throw new ChatError(CUT_OFF);
}

/** Handles one event and returns its name (null when it carried no data). */
function dispatch(raw: string, handlers: StreamHandlers): string | null {
  let event = 'message';
  const data: string[] = [];

  for (const line of raw.split('\n')) {
    if (line.startsWith('event:')) event = line.slice(6).trim();
    else if (line.startsWith('data:')) data.push(line.slice(5).trimStart());
  }
  if (data.length === 0) return null;

  const payload: unknown = JSON.parse(data.join('\n'));

  switch (event) {
    case 'delta':
      handlers.onDelta(String(payload));
      break;
    case 'sources':
      handlers.onSources?.(payload as string[]);
      break;
    case 'error':
      throw new ChatError(String(payload));
  }
  return event;
}