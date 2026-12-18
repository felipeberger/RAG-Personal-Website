import React from 'react';

const EMAIL = /\b[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}\b/;
// Not "\b": "_" is a word character, so "\b" would miss a URL written as "__https://x.com__".
const URL_START = /(?<![A-Za-z0-9])(?:https?:\/\/|www\.)/;
// The assistant often writes the owner's profiles without a scheme ("github.com/felipeberger"). Only these two hosts
// are linked that way: linking every "word.word" would turn "Node.js" and "e.g." into links. Not after a letter,
// digit, "." or "-" (so "notgithub.com" and "gist.github.com" are left alone), and not before more of a host name
// ("github.community").
const BARE_HOST = /(?<![A-Za-z0-9.-])(?:github|linkedin)\.com(?![A-Za-z0-9-])(?:\/[^\s<>"']*)?/;
const URL = new RegExp(`${URL_START.source}[^\\s<>"']+|${BARE_HOST.source}`);

// One regex with two capture groups. String.split puts the captures in the result, so it comes back as
// [text, email, url, text, email, url, ..., text] and the position of a piece says what it is. (Re-testing
// each piece with a regex would be wrong: a URL such as https://x.com/?to=a@b.com also matches the email regex.)
const LINKS = new RegExp(`(${EMAIL.source})|(${URL.source})`, 'g');

const count = (text: string, char: string) => text.split(char).length - 1;

// Characters that end a sentence, or that close markdown the model may write around a link
// ("**https://x.com**", "`https://x.com`", "[https://x.com]"). They are not rendered, so they stay out of the link.
const TRAILING = '.,;:!?*_`]}';

/**
 * A URL in running text usually ends before the punctuation that closes the sentence ("see https://x.com/a.").
 * Splits that trailing punctuation off, keeping a ")" that is balanced by a "(" inside the URL (Wikipedia links).
 */
function splitTrailingPunctuation(url: string): [link: string, trailing: string] {
  let end = url.length;
  while (end > 0) {
    const last = url[end - 1];
    const head = url.slice(0, end);
    if (TRAILING.includes(last)) end--;
    else if (last === ')' && count(head, ')') > count(head, '(')) end--;
    else break;
  }
  return [url.slice(0, end), url.slice(end)];
}

/** Splits text into segments, auto-linking emails and URLs */
function parseContent(text: string): React.ReactNode[] {
  const parts = text.split(LINKS);
  const nodes: React.ReactNode[] = [];

  for (let i = 0; i < parts.length; i += 3) {
    const plain = parts[i];
    const email = parts[i + 1];
    const url = parts[i + 2];

    if (plain) nodes.push(plain);

    if (email) {
      nodes.push(
        <a
          key={`email-${i}`}
          href={`mailto:${email}`}
          target="_blank"
          rel="noopener noreferrer"
          className="message-link"
        >
          {email}
        </a>,
      );
    } else if (url) {
      const [link, trailing] = splitTrailingPunctuation(url);
      // Nothing left after the scheme (for example "https://."): not a link.
      if (link.replace(URL_START, '') === '') {
        nodes.push(url);
        continue;
      }

      const href = link.startsWith('http') ? link : `https://${link}`;
      nodes.push(
        <a
          key={`url-${i}`}
          href={href}
          target="_blank"
          rel="noopener noreferrer"
          className="message-link"
        >
          {link}
        </a>,
      );
      if (trailing) nodes.push(trailing);
    }
  }

  return nodes;
}

/** Message content with auto-linked emails and URLs */
export default function MessageContent({ children }: { children: string }) {
  return <span className="message-content">{parseContent(children)}</span>;
}
