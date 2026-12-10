// What jsdom lacks and Radix uses: pointer capture, scrolling into view, and the resize observer.
import {afterEach} from "vitest"
import {cleanup} from "@testing-library/react"

afterEach(cleanup)

const element = globalThis.Element?.prototype as unknown as Record<string, unknown> | undefined
if (element !== undefined) {
  element.hasPointerCapture ??= () => false
  element.setPointerCapture ??= () => {}
  element.releasePointerCapture ??= () => {}
  element.scrollIntoView ??= () => {}
}

// axe measures icons on a canvas; jsdom has none and says so on every run.
if (globalThis.HTMLCanvasElement !== undefined) {
  globalThis.HTMLCanvasElement.prototype.getContext = (() => null) as unknown as HTMLCanvasElement["getContext"]
}

globalThis.ResizeObserver ??= class {
  observe() {}
  unobserve() {}
  disconnect() {}
} as unknown as typeof ResizeObserver
