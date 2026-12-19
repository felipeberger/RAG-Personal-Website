import { useEffect, useLayoutEffect, useRef, useState, type KeyboardEvent } from 'react';
import { cv } from '../cv/cv';
import CvView from '../cv/CvView';
import { downloadCvPdf } from '../cv/downloadCv';
import AiNotice from './AiNotice';
import PrivacyNotice from './PrivacyNotice';
import ChatMessage from './ChatMessage';
import { classifyCvRequest } from './cvRequests';
import { toApiTurns, type UiMessage } from './history';
import MessageContent from './MessageContent';
import { ChatError, streamChat } from './streamChat';

const SHOW_CV_PROMPT = 'Show me his CV'; // what the footer's "View CV" link asks (answered locally, see cvRequests.ts)
const MAX_INPUT = 600; // matches the API's limit for visitor messages
const FOLLOW_THRESHOLD = 120; // px from the bottom that still counts as "at the bottom"

const SUGGESTIONS = [
  'Show me his CV',
  'What is his experience with Ruby on Rails?',
  'What is his experience with Rust?',
  'What are his main software skills?',
  'What is his consulting experience?',
  'Is he available to start now?'
];

const CV_DEBOUNCE_MS = 600; // brief pause before showing CV so it feels natural

export default function Chat() {
  const [messages, setMessages] = useState<UiMessage[]>([]);
  const [input, setInput] = useState('');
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

  // Scroll to bottom for new messages (unless user scrolled up). A layout effect, so the scroll happens before the
  // browser paints: with a normal effect each streamed chunk was painted once at the old scroll position (the text
  // grown, the docked composer not yet moved) and then corrected, which showed as a jitter between the two.
  useLayoutEffect(() => {
    if (followRef.current && started) {
      window.scrollTo({ top: document.documentElement.scrollHeight });
    }
  }, [messages, started]);

  // The composer is a different element on the landing page and in a conversation (it moves into the dock), so the
  // browser drops its keyboard focus when the first question is sent or "New chat" is used: put it back.
  const wasStartedRef = useRef(false);
  useEffect(() => {
    if (wasStartedRef.current !== started) {
      wasStartedRef.current = started;
      inputRef.current?.focus();
    }
  }, [started]);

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
      // window.setTimeout is typed as number; the bare one becomes NodeJS.Timeout when @types/node is installed.
      cvDebounceRef.current = window.setTimeout(() => {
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
    setInput('');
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

  const composer = (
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
        maxLength={MAX_INPUT}
        autoComplete="off" // never let the browser restore or fill in text after a reload: the box starts empty
        rows={2}
        placeholder="Ask me something"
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
  );

  // The AI disclosure, the privacy panel and the CV link: on the page at all times.
  const footer = (
    <footer className="site-footer">
      <div className="footer-row">
        <div className="footer-item">
          <AiNotice />
        </div>
        <div className="footer-item">
          <PrivacyNotice />
        </div>
        <div className="footer-item">
          <button type="button" className="link-button" onClick={() => void send(SHOW_CV_PROMPT)}>
            <svg className="arrow" viewBox="0 0 10 10" width="10" height="10" fill="currentColor" aria-hidden="true">
              <path d="M2 1l6 4-6 4z" />
            </svg>
            View CV
          </button>
        </div>
        <div className="footer-item">
          <a className="link-button" href={`mailto:${cv.links.email}`}>
            <svg className="arrow" viewBox="0 0 10 10" width="10" height="10" fill="currentColor" aria-hidden="true">
              <path d="M2 1l6 4-6 4z" />
            </svg>
            Contact
          </a>
        </div>
      </div>
    </footer>
  );

  return (
    <div className="app">
    <main className={`page ${started ? 'started' : 'landing'}`}>
      {started ? (
        <header className="topbar">
          <a
            className="brand"
            href="/"
            onClick={(e) => {
              // A plain click starts a new chat; ctrl/cmd/shift-click and middle-click still open the page normally.
              if (e.metaKey || e.ctrlKey || e.shiftKey || e.altKey || e.button !== 0) return;
              e.preventDefault();
              newChat();
            }}
          >
            Felipe Berger
          </a>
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

      {!started && composer}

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

    {started ? (
      /* During a conversation the composer and the footer are one block docked to the bottom of the window. It is
         the last thing on the page, so it sits in the same place whether it is stuck or at the end of the page:
         no switching between the two while an answer streams in (that was the jitter). */
      <div className="dock">
        {composer}
        {footer}
      </div>
    ) : (
      footer
    )}
    </div>
  );
}
