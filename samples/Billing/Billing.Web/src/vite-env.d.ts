/// <reference types="vite/client" />
/// <reference types="@swimmesberger/elarion-contributions/vite-client" />

/** The stamp of this build (vite.config.ts). */
declare const __APP_VERSION__: string

interface ImportMetaEnv {
  readonly VITE_API_URL?: string
}

interface ImportMeta {
  readonly env: ImportMetaEnv
}
