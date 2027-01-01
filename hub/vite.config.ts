import { defineConfig } from 'vite';
import { broughtViteConfig } from 'brought/vite';

export default defineConfig(
  broughtViteConfig({
    base: './',
    outDir: 'dist-web',
    target: 'desktop',
    port: 5175,
  }),
);
