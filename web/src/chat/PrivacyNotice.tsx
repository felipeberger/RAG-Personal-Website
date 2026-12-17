import { cv } from '../cv/cv';

/**
 * A short, closed-by-default panel under the AI notice: what happens to a question. Every statement must stay true of
 * the code (see AGENTS.md, "Chat behavior" and "Deployment"): the page sets no cookies and loads nothing from other
 * hosts (fonts.test.ts), the API logs which chunks matched but not the question (unless debug logging is switched on
 * by hand), and the rate limiter keeps the visitor's address in memory only. A native <details> element: it works
 * without any script and with a keyboard and screen reader out of the box.
 */
export default function PrivacyNotice() {
  return (
    <details className="privacy">
      <summary>Privacy</summary>
      <p>
        Your questions are sent to the assistant, which uses Azure OpenAI (run by Microsoft) to write each answer;
        Microsoft may keep requests for a limited time to check for abuse. The site does not log your questions, apart
        from short debugging sessions, and does not use cookies, analytics or advertising. Your address is held in
        memory only, to limit how many questions one person can ask. Please do not type sensitive personal details.
        Questions about your data: <a href={`mailto:${cv.links.email}`}>{cv.links.email}</a>.
      </p>
    </details>
  );
}
