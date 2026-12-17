import type { ChatTurn } from './streamChat';

/** What the chat page keeps for each message it shows. */
export interface UiMessage extends ChatTurn {
  /** Render the CV under this assistant message. */
  cv?: boolean;
  /** Answered on this page without the assistant (the CV shortcut). Never sent back to the API. */
  local?: boolean;
  /** An answer streamed from the AI model, as opposed to a fixed reply from this page. */
  ai?: boolean;
}

/** The API accepts at most this many messages per request (ChatRequest.MaxMessages). */
export const MAX_MESSAGES = 12;

/**
 * The messages to send to the API: the real conversation only. Local exchanges (the CV shortcut, both the
 * visitor's request and the page's reply) and empty or blank messages are left out, and only the most recent
 * MAX_MESSAGES are kept. Only the role and the content are sent.
 */
export function toApiTurns(messages: readonly UiMessage[]): ChatTurn[] {
  return messages
    .filter((m) => !m.local && m.content.trim() !== '')
    .slice(-MAX_MESSAGES)
    .map(({ role, content }) => ({ role, content }));
}
