/**
 * The Azure Static Web Apps configuration (`staticwebapp.config.json`): security headers and a strict
 * Content-Security-Policy for the built site. vite.config.ts writes it next to index.html on `vite build`; it is
 * generated, not committed, because the policy has to name the API's origin (VITE_API_URL), which is only known at
 * build time. Build tooling only: nothing in the app imports this file.
 */
import { originOf } from './origin';

export interface StaticWebAppConfig {
  globalHeaders: Record<string, string>;
}

/**
 * The origin the browser may call, taken from VITE_API_URL. `undefined` or blank means the API is on the site's own
 * origin. Throws for a value that would make a wrong or too wide policy (see `originOf`).
 */
export function apiOrigin(apiUrl: string | undefined): string | null {
  return originOf(apiUrl, 'VITE_API_URL');
}

/**
 * The policy, directive by directive. Everything not listed is blocked (`default-src 'none'`).
 *
 * - script-src: our own bundles only, no inline script and no `eval`. `'wasm-unsafe-eval'` is needed because the
 *   PDF engine (loaded on demand, see downloadCv.ts) compiles its layout engine from WebAssembly.
 * - worker-src blob: the PDF engine starts its compression worker from a blob URL.
 * - style-src: our own stylesheet only; no inline styles anywhere in the app.
 * - connect-src: this site, plus the API's origin when it is a different one (the chat request), plus data: because
 *   the PDF engine fetches its inlined WebAssembly from a data: URL (without it the engine logs a violation and
 *   falls back to a slower path). A data: URL cannot reach another host, so this opens nothing.
 * - img-src: this site, plus data: images (a favicon or SVG written inline). No image is loaded from elsewhere.
 * - font-src: the self-hosted font (see fonts.test.ts).
 */
export function contentSecurityPolicy(apiUrl?: string): string {
  const api = apiOrigin(apiUrl);
  const directives: [string, string[]][] = [
    ['default-src', ["'none'"]],
    ['script-src', ["'self'", "'wasm-unsafe-eval'"]],
    ['worker-src', ['blob:']],
    ['style-src', ["'self'"]],
    ['img-src', ["'self'", 'data:']],
    ['font-src', ["'self'"]],
    ['connect-src', api ? ["'self'", 'data:', api] : ["'self'", 'data:']],
    ['base-uri', ["'self'"]],
    ['form-action', ["'self'"]],
    ['frame-ancestors', ["'none'"]],
    ['object-src', ["'none'"]],
  ];
  return directives.map(([name, sources]) => `${name} ${sources.join(' ')}`).join('; ');
}

export function staticWebAppConfig(apiUrl?: string): StaticWebAppConfig {
  return {
    globalHeaders: {
      'Content-Security-Policy': contentSecurityPolicy(apiUrl),
      'Strict-Transport-Security': 'max-age=31536000',
      'X-Content-Type-Options': 'nosniff',
      'X-Frame-Options': 'DENY',
      'Referrer-Policy': 'strict-origin-when-cross-origin',
      'Permissions-Policy': 'camera=(), microphone=(), geolocation=(), payment=(), usb=()',
      'Cross-Origin-Opener-Policy': 'same-origin',
    },
  };
}
