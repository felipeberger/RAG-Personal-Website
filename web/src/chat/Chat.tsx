import { useEffect, useRef, useState, type KeyboardEvent } from 'react';
import CvView from '../cv/CvView';
import { downloadCvPdf } from '../cv/downloadCv';
import AiNotice from './AiNotice';
import PrivacyNotice from './PrivacyNotice';
import ChatMessage from './ChatMessage';
import { classifyCvRequest } from './cvRequests';
import { toApiTurns, type UiMessage } from './history';
import MessageContent from './MessageContent';
import { ChatError, streamChat } from './streamChat';

const DEFAULT_PROMPT = "Show me Felipe's CV";
const MAX_INPUT = 600; // matches the API's limit for visitor messages
const FOLLOW_THRESHOLD = 120; // px from the bottom that still counts as "at the bottom"

const SUGGESTIONS = [
  'What is his experience with Ruby on Rails?',
  'What is his experience with Rust?',
  'What are his main software skills?',
  'What is his consulting experience?',
  'Which roles is he looking for?',
  'Is he available to start now?',
  'Download CV',
];

const CV_DEBOUNCE_MS = 600; // brief pause before showing CV so it feels natural

export default function Chat() {
  const [messages, setMessages] = useState<UiMessage[]>([]);
  const [input, setInput] = useState(DEFAULT_PROMPT);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const abortRef = useRef<AbortController | null>(null);
  const followRef = useRef(true); // keep the newest text in view?
  const cvDebounceRef = useRef(0 as number); // CV debounce timer
  const downloadingRef = useRef(false); // a PDF is being built: ignore further download requests
  const inputRef = useRef<HTMLTextAreaElement>(null);

  const started = messages.length > 0;

  // Follow the newest text, unless the visitor has scrolled up to read something.
  useEffect(() => {
    const onScroll = () => {
      const distance = document.documentElement.scrollHeight - (window.scrollY + window.innerHeight);
      followRef.current = distance < FOLLOW_THRESHOLD;
    };
    window.addEventListener('scroll', onScroll, { passive: true });
    return () => window.removeEventListener('scroll', onScroll);
  }, []);

  // Scroll to bottom for new messages (unless user scrolled up)
  useEffect(() => {
    if (followRef.current && started) {
      window.scrollTo({ top: document.documentElement.scrollHeight });
    }
  }, [messages, started]);

  useEffect(() => () => abortRef.current?.abort(), []);

  // Cleanup CV debounce timer on unmount
  useEffect(() => () => {
    if (cvDebounceRef.current) {
      clearTimeout(cvDebounceRef.current);
    }
  }, []);

  async function send(text: string) {
    const question = text.trim();
    if (!question || busy) return;

    // Requests to see or download the CV are answered locally, without calling the assistant (see cvRequests.ts).
    const cvRequest = classifyCvRequest(question);
    if (cvRequest === 'download' && downloadingRef.current) return; // one PDF at a time

    // Clear any pending CV debounce timer
    if (cvDebounceRef.current) {
      clearTimeout(cvDebounceRef.current);
      cvDebounceRef.current = 0;
    }

    setError(null);
    setInput('');

    // Local exchanges (the visitor's request and this page's reply) are flagged so they are never sent to the API.
    if (cvRequest === 'download') {
      downloadingRef.current = true;
      const asked: UiMessage = { role: 'user', content: question, local: true };
      setMessages((prev) => [...prev, asked, { role: 'assistant', content: 'Preparing your CV download...', local: true }]);
      try {
        await downloadCvPdf();
        setMessages((prev) => [...prev.slice(0, -1), { role: 'assistant', content: 'CV downloaded! Check your downloads folder.', local: true }]);
      } catch {
        setMessages((prev) => [...prev.slice(0, -1), { role: 'assistant', content: "Sorry, couldn't generate the PDF. Try again?", local: true }]);
      } finally {
        downloadingRef.current = false;
      }
      return;
    }

    if (cvRequest === 'show') {
      // Show "thinking" briefly, then show formatted CV
      const asked: UiMessage = { role: 'user', content: question, local: true };
      setMessages((prev) => [...prev, asked, { role: 'assistant', content: '', local: true }]);
      cvDebounceRef.current = setTimeout(() => {
        // Prevent auto-scroll to bottom when CV appears - keep view at top
        followRef.current = false;
        setMessages((prev) => [
          ...prev.slice(0, -1),
          { role: 'assistant', content: "Here's Felipe's CV.", cv: true, local: true },
        ]);
        cvDebounceRef.current = 0;
        // Re-enable auto-scroll after a brief moment so subsequent messages scroll normally
        setTimeout(() => { followRef.current = true; }, 100);
      }, CV_DEBOUNCE_MS);
      return;
    }

    // The visitor just asked something: show the new answer as it streams in.
    followRef.current = true;
    const outgoing: UiMessage[] = [...messages, { role: 'user', content: question }];
    setMessages([...outgoing, { role: 'assistant', content: '', ai: true }]);
    setBusy(true);

    const controller = new AbortController();
    abortRef.current = controller;

    try {
      await streamChat(
        toApiTurns(outgoing),
        {
          onDelta: (t) =>
            setMessages((prev) => {
              const last = prev[prev.length - 1];
              return [...prev.slice(0, -1), { ...last, content: last.content + t }];
            }),
        },
        controller.signal,
      );
    } catch (e) {
      if (!controller.signal.aborted) {
        setError(e instanceof ChatError ? e.message : 'Something went wrong. Try again.');
        // Give the question back, so the visitor can send it again without retyping (unless they already typed).
        setInput((current) => (current === '' ? question : current));
      }
    } finally {
      setBusy(false);
      // Drop an empty placeholder so it is never sent back to the API (it rejects empty messages).
      setMessages((prev) => {
        const last = prev[prev.length - 1];
        return last?.role === 'assistant' && last.content === '' ? prev.slice(0, -1) : prev;
      });
    }
  }

  function newChat() {
    abortRef.current?.abort();
    if (cvDebounceRef.current) {
      clearTimeout(cvDebounceRef.current);
      cvDebounceRef.current = 0;
    }
    setMessages([]);
    setError(null);
    setBusy(false);
    setInput(DEFAULT_PROMPT);
    followRef.current = true;
    window.scrollTo({ top: 0 });
    // The "New chat" button disappears with the conversation: move focus to the question box instead of the page.
    inputRef.current?.focus();
  }

  function onSubmit(e: React.FormEvent<HTMLFormElement>) {
    e.preventDefault();
    void send(input);
  }

  function onKeyDown(e: KeyboardEvent<HTMLTextAreaElement>) {
    if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing) {
      e.preventDefault();
      void send(input);
    }
  }

  return (
    <main className={`page ${started ? 'started' : 'landing'}`}>
      {started ? (
        <header className="topbar">
          <span>Felipe Berger</span>
          <button type="button" onClick={newChat}>
            New chat
          </button>
        </header>
      ) : (
        <header className="hero">
          <h1>Felipe Berger</h1>
          <p>Product engineer in Canberra. Ask about his work, projects and skills.</p>
        </header>
      )}

      {started && (
        <div className="log" role="log" aria-live="polite" aria-busy={busy}>
          {messages.map((m, i) => (
            <ChatMessage key={i} message={m}>
              {m.cv && <CvView />}
            </ChatMessage>
          ))}
          {error && (
            <p className="error" role="alert">
              <MessageContent>{error}</MessageContent>
            </p>
          )}
        </div>
      )}

      <form className="composer" onSubmit={onSubmit}>
        <label htmlFor="question" className="sr-only">
          Your question
        </label>
        <textarea
          id="question"
          ref={inputRef}
          value={input}
          onChange={(e) => setInput(e.target.value)}
          onKeyDown={onKeyDown}
          onFocus={(e) => {
            // The prefilled question is replaced by typing, not edited.
            if (e.target.value === DEFAULT_PROMPT) e.target.select();
          }}
          maxLength={MAX_INPUT}
          rows={started ? 2 : 3}
          placeholder={started ? 'Ask a follow-up' : 'Ask about his experience, projects or availability'}
        />
        <div className="composer-actions">
          {busy ? (
            <button type="button" className="icon" aria-label="Stop" onClick={() => abortRef.current?.abort()}>
              <svg viewBox="0 0 24 24" width="16" height="16" fill="currentColor" aria-hidden="true">
                <rect x="6" y="6" width="12" height="12" rx="2" />
              </svg>
            </button>
          ) : (
            <button type="submit" className="icon" aria-label="Send" disabled={!input.trim()}>
              <svg
                viewBox="0 0 24 24"
                width="18"
                height="18"
                fill="none"
                stroke="currentColor"
                strokeWidth="2.2"
                strokeLinecap="round"
                strokeLinejoin="round"
                aria-hidden="true"
              >
                <path d="M12 19V5M5 12l7-7 7 7" />
              </svg>
            </button>
          )}
        </div>
      </form>

      <AiNotice onViewCv={() => void send(DEFAULT_PROMPT)} />
      <PrivacyNotice />

      {!started && (
        <ul className="suggestions">
          {SUGGESTIONS.map((q) => (
            <li key={q}>
              <button
                type="button"
                onClick={() => {
                  void send(q);
                  // The chips disappear once the conversation starts: keep keyboard focus in the question box.
                  inputRef.current?.focus();
                }}
              >
                {q}
              </button>
            </li>
          ))}
        </ul>
      )}
    </main>
  );
}
