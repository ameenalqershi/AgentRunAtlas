import react from '@vitejs/plugin-react';
import { defineConfig } from 'vitest/config';

// The host embeds `dist`. In development, requests go to a host started with `agentrunatlas up`.
const host = process.env.ATLAS_HOST ?? 'http://127.0.0.1:47820';

export default defineConfig({
  plugins: [react()],
  build: { target: 'es2023', sourcemap: false, chunkSizeWarningLimit: 700 },
  server: {
    host: '127.0.0.1',
    proxy: {
      '/api': {
        target: host,
        changeOrigin: true,
        // The host accepts only its own origin.
        configure: (proxy) => proxy.on('proxyReq', (request) => request.setHeader('origin', new URL(host).origin)),
      },
    },
  },
  test: { include: ['tests/**/*.test.ts'] },
});
