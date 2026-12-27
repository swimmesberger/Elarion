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


globalThis.ResizeObserver ??= class {
  observe() {}
  unobserve() {}
  disconnect() {}
} as unknown as typeof ResizeObserver
