import type { ReactNode } from 'react';
import type { UiMessage } from './history';
import MessageContent from './MessageContent';

/** Who is speaking, for screen readers (the visual layout already shows it). */
function speaker(message: UiMessage): string {
  if (message.role === 'user') return 'You: ';
  return message.ai ? 'Assistant, AI answer: ' : 'Assistant: ';
}

/**
 * One message in the chat log. Answers streamed from the AI model carry a small "AI" badge, so they are visibly
 * different from the fixed replies this page gives itself (the CV shortcut). `children` render after the text
 * (the CV, for the "Here's Felipe's CV." reply).
 */
export default function ChatMessage({ message, children }: { message: UiMessage; children?: ReactNode }) {
  return (
    <div className={`msg ${message.role}`}>
      <span className="sr-only">{speaker(message)}</span>
      {message.role === 'assistant' && message.ai && (
        <span className="ai-badge" aria-hidden="true">
          AI
        </span>
      )}
      {message.content ? <MessageContent>{message.content}</MessageContent> : <span className="thinking">Thinking</span>}
      {children}
    </div>
  );
}
