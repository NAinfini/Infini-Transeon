import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// Relative base: the host serves dist/ from a WebView2 virtual host folder mapping.
export default defineConfig({
  base: './',
  plugins: [react()],
  build: { outDir: 'dist', emptyOutDir: true, sourcemap: false },
  // The dev server may also serve the shared brand assets at the repository root.
  server: { port: 5179, strictPort: true, fs: { allow: ['.', '../../assets/brand'] } },
});
