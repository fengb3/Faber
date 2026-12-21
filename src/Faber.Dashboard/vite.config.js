import { defineConfig } from 'vite';

export default defineConfig({
    build: {
        modulePreload: false,
        rollupOptions: {
            output: { entryFileNames: 'dashboard.js', assetFileNames: 'dashboard[extname]' },
        },
    },
});
