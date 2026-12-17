import { defineConfig, type Plugin } from 'vitest/config';
import react from '@vitejs/plugin-react';
import { siteHeadTags } from './src/hosting/siteMeta';
import { staticWebAppConfig } from './src/hosting/staticWebAppConfig';

// In dev, /api/* is proxied to the .NET API so the browser sees one origin (no CORS).
// In production the API lives on its own host: set VITE_API_URL at build time and add the
// site's origin to AzureOpenAI:AllowedOrigins on the API.

/**
 * `vite build` also writes staticwebapp.config.json (security headers and the Content-Security-Policy). It is
 * generated because the policy names the API's origin, VITE_API_URL, which only the build knows.
 */
function staticWebAppConfigPlugin(): Plugin {
  let apiUrl: string | undefined;
  return {
    name: 'static-web-app-config',
    apply: 'build',
    configResolved(config) {
      apiUrl = config.env.VITE_API_URL as string | undefined;
    },
    generateBundle() {
      this.emitFile({
        type: 'asset',
        fileName: 'staticwebapp.config.json',
        source: `${JSON.stringify(staticWebAppConfig(apiUrl), null, 2)}\n`,
      });
    },
  };
}

/** `vite build` adds the canonical link and og:url for the public address in VITE_SITE_URL (nothing when unset). */
function siteMetaPlugin(): Plugin {
  let siteUrl: string | undefined;
  return {
    name: 'site-meta',
    apply: 'build',
    configResolved(config) {
      siteUrl = config.env.VITE_SITE_URL as string | undefined;
    },
    transformIndexHtml() {
      return siteHeadTags(siteUrl);
    },
  };
}

export default defineConfig({
  plugins: [react(), staticWebAppConfigPlugin(), siteMetaPlugin()],
  server: {
    port: 5173,
    proxy: {
      '/api': { target: 'http://localhost:5000', changeOrigin: true },
    },
  },
  test: {
    // Plain logic and server-side rendering only, so no DOM environment is needed.
    environment: 'node',
    include: ['src/**/*.test.{ts,tsx}'],
    // fonts.test.ts reads the stylesheet source (styles.css?raw); by default Vitest replaces CSS with an empty string.
    css: { include: [/styles\.css/] },
  },
});
