// Type-checked only (tsconfig.test.json): the structurally typed plugin must be accepted by Vite's own config type,
// without this package importing Vite at runtime.
import {defineConfig, type Plugin} from "vite"
import {elarionUiModules} from "../src/vite.js"

const plugin: Plugin = elarionUiModules()

export default defineConfig({plugins: [plugin, elarionUiModules()]})
