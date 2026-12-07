/// <reference types="vite/client" />
/// <reference types="@swimmesberger/elarion-contributions/vite-client" />

interface ImportMetaEnv {
  readonly VITE_API_URL?: string
}

interface ImportMeta {
  readonly env: ImportMetaEnv
}
