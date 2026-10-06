import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

// npm run build writes the page to ../wwwroot: the API serves it and deploy.mjs uploads it to Dynamics 365 as web
// resources. Relative paths and fixed file names, because each file is a web resource whose name must not change.
export default defineConfig({
  plugins: [react()],
  base: './',
  build: {
    outDir: '../wwwroot',
    emptyOutDir: true,
    rollupOptions: {
      input: { index: 'index.html', redirect: 'redirect.html' },
      output: { entryFileNames: 'assets/[name].js', chunkFileNames: 'assets/[name].js', assetFileNames: 'assets/[name][extname]' },
    },
  },
  server: { proxy: { '/api': 'http://localhost:5039' } },
})
