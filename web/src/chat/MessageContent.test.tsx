import { renderToStaticMarkup } from 'react-dom/server';
import { describe, expect, it } from 'vitest';
import MessageContent from './MessageContent';

const render = (text: string) => renderToStaticMarkup(<MessageContent>{text}</MessageContent>);

/** The links in the rendered markup as { href, text }. */
function links(html: string) {
  return [...html.matchAll(/<a [^>]*href="([^"]*)"[^>]*>([^<]*)<\/a>/g)].map((m) => ({ href: m[1], text: m[2] }));
}

describe('plain text', () => {
  it('is wrapped in the message span and left unchanged', () => {
    expect(render('Hello world')).toBe('<span class="message-content">Hello world</span>');
  });

  it('renders an empty message as an empty span', () => {
    expect(render('')).toBe('<span class="message-content"></span>');
  });

  it('keeps newlines and spacing', () => {
    expect(render('line one\nline two  spaced')).toContain('line one\nline two  spaced');
  });

  it('escapes HTML instead of rendering it', () => {
    const html = render('<script>alert(1)</script> & <b>bold</b>');

    expect(html).not.toContain('<script');
    expect(html).not.toContain('<b>');
    expect(html).toContain('&lt;script&gt;alert(1)&lt;/script&gt; &amp; &lt;b&gt;bold&lt;/b&gt;');
  });

  it.each(['javascript:alert(1)', 'data:text/html,<h1>x</h1>', 'ftp://example.com/file', 'file:///etc/passwd'])(
    'does not link the scheme in %s',
    (text) => {
      expect(links(render(text))).toEqual([]);
    },
  );
});

describe('email addresses', () => {
  it('links an address as mailto, opening safely in a new tab', () => {
    const html = render('felipe@example.com');

    expect(html).toContain('href="mailto:felipe@example.com"');
    expect(html).toContain('target="_blank"');
    expect(html).toContain('rel="noopener noreferrer"');
    expect(html).toContain('class="message-link"');
  });

  it.each(['a.b+tag@sub.example.co.uk', 'first_last@example.io', 'x@y.org'])('links %s', (address) => {
    expect(links(render(address))).toEqual([{ href: `mailto:${address}`, text: address }]);
  });

  it('leaves the sentence around an address untouched', () => {
    const html = render('Write to a@b.com today.');

    expect(links(html)).toEqual([{ href: 'mailto:a@b.com', text: 'a@b.com' }]);
    expect(html).toContain('Write to ');
    expect(html).toContain('</a> today.');
  });

  it('does not include a full stop after the address', () => {
    expect(links(render('Email me at a@b.com.'))[0].text).toBe('a@b.com');
  });

  it.each(['@handle', 'user@', 'foo@bar', 'not an @ address', 'a@b.c'])('does not link "%s"', (text) => {
    expect(links(render(text))).toEqual([]);
  });
});

describe('URLs', () => {
  it.each(['https://example.com', 'http://example.com/path', 'https://example.com/a/b?x=1#frag'])(
    'links %s with the same href',
    (url) => {
      const [link] = links(render(`See ${url} now`));

      expect(link.text).toBe(url);
      expect(link.href).toBe(url.replace(/&/g, '&amp;'));
    },
  );

  it('opens URLs safely in a new tab', () => {
    const html = render('https://example.com');

    expect(html).toContain('target="_blank"');
    expect(html).toContain('rel="noopener noreferrer"');
  });

  it('adds https:// to a www address but shows it as written', () => {
    expect(links(render('Visit www.example.com/page'))).toEqual([
      { href: 'https://www.example.com/page', text: 'www.example.com/page' },
    ]);
  });

  it('escapes ampersands in the href', () => {
    expect(links(render('https://example.com/?a=1&b=2'))[0].href).toBe('https://example.com/?a=1&amp;b=2');
  });

  it('stops at whitespace and quotes', () => {
    expect(links(render('"https://example.com/x" and more'))[0].text).toBe('https://example.com/x');
  });

  it.each([
    ['See https://example.com/page.', 'https://example.com/page', '.'],
    ['Is it https://example.com/page?', 'https://example.com/page', '?'],
    ['Try https://example.com/page, then', 'https://example.com/page', ', then'],
    ['(see https://example.com/page)', 'https://example.com/page', ')'],
    ['He said: https://example.com/page!', 'https://example.com/page', '!'],
    ['https://example.com/page;', 'https://example.com/page', ';'],
  ])('keeps punctuation that ends the sentence out of the link: %s', (text, url, after) => {
    const html = render(text);

    expect(links(html)).toEqual([{ href: url, text: url }]);
    expect(html).toContain(`</a>${after}`);
  });

  it.each([
    ['**https://example.com/page**', 'https://example.com/page', '</a>**'],
    ['__https://example.com/page__', 'https://example.com/page', '</a>__'],
    ['`https://example.com/page`', 'https://example.com/page', '</a>`'],
    ['[https://example.com/page]', 'https://example.com/page', '</a>]'],
    ['{https://example.com/page}', 'https://example.com/page', '</a>}'],
    ['[site](https://example.com/page)', 'https://example.com/page', '</a>)'],
    ['**see https://example.com/page.**', 'https://example.com/page', '</a>.**'],
  ])('keeps markdown characters around a URL out of the link: %s', (text, url, after) => {
    const html = render(text);

    expect(links(html)).toEqual([{ href: url, text: url }]);
    expect(html).toContain(after);
  });

  it.each(['https://.', 'See https://... for more', 'www.'])('does not link a URL with nothing after the scheme: %s', (text) => {
    expect(links(render(text))).toEqual([]);
  });

  it('keeps balanced parentheses that belong to the URL', () => {
    const url = 'https://en.wikipedia.org/wiki/Rust_(programming_language)';

    expect(links(render(`Read ${url}.`))).toEqual([{ href: url, text: url }]);
  });

  it('links a URL that contains an @ as a URL, not as an email address', () => {
    const url = 'https://example.com/redirect?to=felipe@example.com';

    const found = links(render(`Open ${url}`));

    expect(found).toEqual([{ href: url, text: url }]);
    expect(render(url)).not.toContain('mailto:');
  });

  it('links a user-info style URL as a single link', () => {
    expect(links(render('https://user@example.com/path'))).toEqual([
      { href: 'https://user@example.com/path', text: 'https://user@example.com/path' },
    ]);
  });
});

describe('GitHub and LinkedIn written without a scheme', () => {
  it('links the profiles in a real answer, keeping the comma and full stop out of the links', () => {
    const html = render(
      'His code is available on GitHub at github.com/felipeberger, and his professional profile is on LinkedIn at linkedin.com/in/felipe-berger.',
    );

    expect(links(html)).toEqual([
      { href: 'https://github.com/felipeberger', text: 'github.com/felipeberger' },
      { href: 'https://linkedin.com/in/felipe-berger', text: 'linkedin.com/in/felipe-berger' },
    ]);
    expect(html).toContain('</a>, and his');
    expect(html).toContain('</a>.');
  });

  it('links a host with no path', () => {
    expect(links(render('See github.com for more'))).toEqual([{ href: 'https://github.com', text: 'github.com' }]);
  });

  it('links it inside markdown characters', () => {
    expect(links(render('**github.com/felipeberger**'))).toEqual([
      { href: 'https://github.com/felipeberger', text: 'github.com/felipeberger' },
    ]);
  });

  it('does not link it twice when a scheme or www. is written', () => {
    expect(links(render('https://github.com/a and www.linkedin.com/in/b'))).toEqual([
      { href: 'https://github.com/a', text: 'https://github.com/a' },
      { href: 'https://www.linkedin.com/in/b', text: 'www.linkedin.com/in/b' },
    ]);
  });

  it.each(['notgithub.com/x', 'gist.github.com/x', 'github.community', 'github.company/x', 'Node.js and e.g. this', 'example.com/page'])(
    'does not link "%s"',
    (text) => {
      expect(links(render(text))).toEqual([]);
    },
  );

  it('still links an email address at one of these hosts as an email', () => {
    expect(links(render('me@github.com'))).toEqual([{ href: 'mailto:me@github.com', text: 'me@github.com' }]);
  });
});

describe('several links in one message', () => {
  it('links every email and URL, in order, keeping the text between them', () => {
    const html = render('Mail a@b.com or c@d.org, see https://one.example and www.two.example, thanks');

    expect(links(html)).toEqual([
      { href: 'mailto:a@b.com', text: 'a@b.com' },
      { href: 'mailto:c@d.org', text: 'c@d.org' },
      { href: 'https://one.example', text: 'https://one.example' },
      { href: 'https://www.two.example', text: 'www.two.example' },
    ]);
    expect(html).toContain('Mail ');
    expect(html).toContain(' or ');
    expect(html).toContain(', thanks');
  });

  it('links all of many addresses (no state is carried from one match to the next)', () => {
    const addresses = Array.from({ length: 12 }, (_, i) => `person${i}@example.com`);

    expect(links(render(addresses.join(' '))).map((l) => l.text)).toEqual(addresses);
  });

  it('links all of many URLs', () => {
    const urls = Array.from({ length: 12 }, (_, i) => `https://example.com/page/${i}`);

    expect(links(render(urls.join('\n'))).map((l) => l.text)).toEqual(urls);
  });

  it('handles alternating emails and URLs', () => {
    const items = ['a@b.com', 'https://x.example/1', 'c@d.com', 'https://x.example/2', 'e@f.com'];

    expect(links(render(items.join(' | '))).map((l) => l.text)).toEqual(items);
  });

  it('gives the same result when rendered twice', () => {
    const text = 'a@b.com and https://example.com and c@d.com';

    expect(render(text)).toBe(render(text));
  });
});
