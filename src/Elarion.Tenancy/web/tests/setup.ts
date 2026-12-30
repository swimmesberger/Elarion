// What jsdom lacks and Radix uses: pointer capture, scrolling into view, and the resize observer.
import {afterEach} from "vitest"
import {cleanup, configure} from "@testing-library/react"

afterEach(cleanup)

// A page loads its first screen in steps, which takes longer than the usual second on a machine that builds beside it.
configure({asyncUtilTimeout: 10_000})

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
