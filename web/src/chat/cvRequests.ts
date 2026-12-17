export type CvRequest = 'show' | 'download';

// A message is a CV request only when it is built entirely from the words people use to ask for the CV
// ("show me his CV", "can I get the resume as a PDF") and names the CV. Anything else that merely mentions the CV
// ("What does his CV say about Rust?") is a real question and goes to the assistant.
const CV_WORDS = new Set(['cv', 'resume', 'résumé', 'resumé']);
const DOWNLOAD_VERBS = new Set(['download', 'save', 'export', 'get', 'grab', 'send', 'email', 'share', 'give']);
const SHOW_VERBS = new Set(['show', 'see', 'view', 'open', 'display', 'look', 'read']);
const FILLER = new Set([
  'please', 'pls', 'can', 'could', 'may', 'would', 'will', 'i', 'you', 'we', 'me', 'us', 'my', 'your', 'the', 'a', 'an',
  'his', "felipe's", 'felipes', 'felipe', 'copy', 'of', 'as', 'pdf', 'file', 'now', 'to', 'for', 'let', 'want', 'like',
  "i'd", 'id', 'have', 'at', 'quick', 'over', 'take', 'out', 'it', 'with',
]);

const MAX_WORDS = 10;

function words(text: string): string[] {
  return text.toLowerCase().replace(/[\u2018\u2019]/g, "'").match(/[a-zà-ÿ']+/g) ?? [];
}

/** Says whether a message asks to see the CV, to download it, or is something else (null). */
export function classifyCvRequest(question: string): CvRequest | null {
  const tokens = words(question);
  if (tokens.length === 0 || tokens.length > MAX_WORDS) return null;
  if (!tokens.some((t) => CV_WORDS.has(t))) return null;

  const onlyRequestWords = tokens.every(
    (t) => CV_WORDS.has(t) || DOWNLOAD_VERBS.has(t) || SHOW_VERBS.has(t) || FILLER.has(t),
  );
  if (!onlyRequestWords) return null;

  return tokens.some((t) => DOWNLOAD_VERBS.has(t)) ? 'download' : 'show';
}
