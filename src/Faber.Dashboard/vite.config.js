import { defineConfig } from 'vite';

export default defineConfig(({ mode }) => ({
    build: mode === 'integration' || mode === 'sdk' ? {
        emptyOutDir: false,
        lib: { entry: 'src/' + mode + '.ts', formats: ['es'], fileName: () => mode + '.js' },
    } : {
        modulePreload: false,
        rollupOptions: {
            output: { entryFileNames: 'dashboard.js', assetFileNames: 'dashboard[extname]' },
        },
    },
}));
