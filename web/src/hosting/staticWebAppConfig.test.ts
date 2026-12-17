import { describe, expect, it } from 'vitest';
import { apiOrigin, contentSecurityPolicy, staticWebAppConfig } from './staticWebAppConfig';

/** Directive name -> its sources, from the policy string. */
function directives(policy: string): Map<string, string[]> {
  return new Map(
    policy.split('; ').map((part) => {
      const [name, ...sources] = part.split(' ');
      return [name, sources] as [string, string[]];
    }),
  );
}

describe('apiOrigin', () => {
  it('is null when the API is on the same origin', () => {
    expect(apiOrigin(undefined)).toBeNull();
    expect(apiOrigin('')).toBeNull();
    expect(apiOrigin('   ')).toBeNull();
  });

  it('keeps only the origin: a path, query or trailing slash never reaches the policy', () => {
    expect(apiOrigin('https://api.example.com')).toBe('https://api.example.com');
    expect(apiOrigin('https://api.example.com/')).toBe('https://api.example.com');
    expect(apiOrigin(' https://api.example.com/v1/chat?x=1 ')).toBe('https://api.example.com');
    expect(apiOrigin('https://api.example.com:8443/')).toBe('https://api.example.com:8443');
  });

  it('accepts plain http only for the local machine', () => {
    expect(apiOrigin('http://localhost:5000')).toBe('http://localhost:5000');
    expect(apiOrigin('http://127.0.0.1:5000')).toBe('http://127.0.0.1:5000');
    expect(() => apiOrigin('http://api.example.com')).toThrow(/https/);
    expect(() => apiOrigin('http://localhost.evil.example')).toThrow(/https/);
  });

  it('rejects values that are not an absolute http(s) URL', () => {
    expect(() => apiOrigin('api.example.com')).toThrow(/absolute URL/);
    expect(() => apiOrigin('/api')).toThrow(/absolute URL/);
    expect(() => apiOrigin('ftp://api.example.com')).toThrow(/https/);
    expect(() => apiOrigin('javascript:alert(1)')).toThrow(/https/);
  });
});

describe('contentSecurityPolicy', () => {
  const policy = directives(contentSecurityPolicy('https://api.example.com'));

  it('blocks everything that is not listed', () => {
    expect(policy.get('default-src')).toEqual(["'none'"]);
  });

  it('runs only our own scripts, with WebAssembly for the PDF engine and no inline code or eval', () => {
    expect(policy.get('script-src')).toEqual(["'self'", "'wasm-unsafe-eval'"]);
    const all = [...policy.values()].flat();
    expect(all).not.toContain("'unsafe-inline'");
    expect(all).not.toContain("'unsafe-eval'");
    expect(all).not.toContain('*');
  });

  it('allows the PDF engine its blob worker and nothing else', () => {
    expect(policy.get('worker-src')).toEqual(['blob:']);
  });

  it('takes styles, fonts and images from this site only (plus inline data: images)', () => {
    expect(policy.get('style-src')).toEqual(["'self'"]);
    expect(policy.get('font-src')).toEqual(["'self'"]);
    expect(policy.get('img-src')).toEqual(["'self'", 'data:']);
  });

  it('lets the page call this site and the API origin, and no other host (data: is the PDF engine reading its own wasm)', () => {
    expect(policy.get('connect-src')).toEqual(["'self'", 'data:', 'https://api.example.com']);
  });

  it('calls only this site when no API URL is set (linked backend, same origin)', () => {
    expect(directives(contentSecurityPolicy()).get('connect-src')).toEqual(["'self'", 'data:']);
    expect(directives(contentSecurityPolicy('')).get('connect-src')).toEqual(["'self'", 'data:']);
  });

  it('cannot be framed, embedded, re-based or used to post forms elsewhere', () => {
    expect(policy.get('frame-ancestors')).toEqual(["'none'"]);
    expect(policy.get('object-src')).toEqual(["'none'"]);
    expect(policy.get('base-uri')).toEqual(["'self'"]);
    expect(policy.get('form-action')).toEqual(["'self'"]);
  });

  it('has no directive twice (browsers ignore the second one)', () => {
    const names = contentSecurityPolicy('https://api.example.com')
      .split('; ')
      .map((part) => part.split(' ')[0]);
    expect(new Set(names).size).toBe(names.length);
  });

  it('refuses to build a policy from a bad API URL', () => {
    expect(() => contentSecurityPolicy('http://api.example.com')).toThrow();
  });
});

describe('staticWebAppConfig', () => {
  const headers = staticWebAppConfig('https://api.example.com').globalHeaders;

  it('carries the policy for the given API origin', () => {
    expect(headers['Content-Security-Policy']).toBe(contentSecurityPolicy('https://api.example.com'));
  });

  it('sends the usual hardening headers', () => {
    expect(headers['X-Content-Type-Options']).toBe('nosniff');
    expect(headers['X-Frame-Options']).toBe('DENY');
    expect(headers['Referrer-Policy']).toBe('strict-origin-when-cross-origin');
    expect(headers['Strict-Transport-Security']).toMatch(/^max-age=\d{7,}$/);
    expect(headers['Cross-Origin-Opener-Policy']).toBe('same-origin');
    expect(headers['Permissions-Policy']).toContain('camera=()');
    expect(headers['Permissions-Policy']).toContain('microphone=()');
    expect(headers['Permissions-Policy']).toContain('geolocation=()');
  });

  it('has no empty header value', () => {
    for (const [name, value] of Object.entries(headers)) expect(value, name).not.toBe('');
  });

  it('is plain JSON that Static Web Apps can read', () => {
    const roundTripped = JSON.parse(JSON.stringify(staticWebAppConfig()));
    expect(Object.keys(roundTripped)).toEqual(['globalHeaders']);
  });
});
