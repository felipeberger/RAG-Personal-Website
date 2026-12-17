/**
 * The origin (scheme, host and port, no path) of a build-time address such as VITE_API_URL or VITE_SITE_URL.
 * `undefined` or blank means "not set" and gives null. Throws for anything that would make a wrong or too wide
 * policy or tag: a value that is not an absolute URL, or plain http (only the local machine may use it, for a
 * local production-like build). Build tooling only: nothing in the app imports this file.
 */
export function originOf(value: string | undefined, variable: string): string | null {
  const trimmed = value?.trim();
  if (!trimmed) return null;

  let url: URL;
  try {
    url = new URL(trimmed);
  } catch {
    throw new Error(`${variable} must be an absolute URL such as https://example.com (got "${trimmed}").`);
  }
  const local = ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname);
  if (url.protocol !== 'https:' && !(url.protocol === 'http:' && local)) {
    throw new Error(`${variable} must use https (got "${trimmed}"); plain http is only accepted for localhost.`);
  }
  return url.origin;
}
