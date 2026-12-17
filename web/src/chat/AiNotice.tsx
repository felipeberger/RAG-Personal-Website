/**
 * Always visible under the composer, on the landing page and during a conversation. The first thing a visitor can do
 * is show the CV (answered without the AI), so the notice cannot wait for a first AI answer.
 */
export default function AiNotice({ onViewCv }: { onViewCv: () => void }) {
  return (
    <p className="notice">
      AI assistant. Answers come from Felipe's CV and project notes and can be wrong or incomplete. Check the CV or
      contact him for anything important.{' '}
      <button type="button" className="link-button" onClick={onViewCv}>
        View CV
      </button>
    </p>
  );
}
