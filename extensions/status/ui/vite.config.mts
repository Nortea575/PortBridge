import { fileURLToPath } from 'node:url'
import shared from '../../../ui/vite.config.ts'

const ui = fileURLToPath(new URL('../../../ui/', import.meta.url)).replaceAll('\\', '/')
export default {
  ...shared,
  publicDir: ui + 'public',
  resolve: {
    alias: {
      vue: ui + 'node_modules/vue/dist/vue.runtime.esm-bundler.js',
      '@lucide/vue': ui + 'node_modules/@lucide/vue/dist/esm/lucide-vue.mjs',
    },
  },
}
