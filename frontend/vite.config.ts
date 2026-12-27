import tailwindcss from '@tailwindcss/vite'
import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

export default defineConfig({
  plugins: [react(), tailwindcss()],
  server: {
    // The API runs on :5208 in development; proxying keeps the browser same-origin.
    proxy: { '/api': 'http://localhost:5208' },
  },
})
