import adapter from '@sveltejs/adapter-auto';
import { sveltekit } from '@sveltejs/kit/vite';
import { defineConfig } from 'vite';

/** newrouter base URL for the /mcp dev proxy (Docker: http://newrouter:8080). */
const ROUTER_URL = process.env.ROUTER_URL || 'http://localhost:8080';

export default defineConfig({
  plugins: [sveltekit({
    compilerOptions: { runes: ({ filename }) =>
      filename.split(/[/\\]/).includes('node_modules') ? undefined : true },
    adapter: adapter()
  })],
  server: {
    host: '0.0.0.0',
    proxy: {
      // The router has no CORS headers, so the browser talks to it same-origin through Vite.
      // The router still checks the Origin header: add this page's origin to Mcp__AllowedOrigins.
      '/mcp': { target: ROUTER_URL, changeOrigin: true },
      '/api': {
        target: process.env.ROUTER_INTERNAL_URL || 'http://localhost:5000',
        changeOrigin: true,
        rewrite: (path) => path.replace(/^\/api/, '')
      }
    }
  }
});
