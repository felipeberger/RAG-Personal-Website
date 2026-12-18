/**
 * The AI disclosure, in the page footer on the landing page and during a conversation: a closed-by-default native
 * <details> (keyboard and screen reader ready, no script), the same as the privacy panel. The "AI" badge on each
 * streamed answer is what tells a visitor an answer came from the model; this panel explains it.
 */
export default function AiNotice() {
  return (
    <details className="disclosure ai-notice" name="footer-panel">
      <summary>AI disclosure</summary>
      <p>
        AI assistant. Answers come from Felipe's CV and project notes and can be wrong or incomplete. Check the CV or
        contact him for anything important.
      </p>
    </details>
  );
}
