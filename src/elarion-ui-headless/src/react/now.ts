// The time, for texts that change while a page stays open ("5 minutes ago"). One timer serves every component.
import {useSyncExternalStore} from "react"

const STEP = 30_000

const listeners = new Set<() => void>()
let timer: ReturnType<typeof setInterval> | undefined

function subscribe(listener: () => void): () => void {
  listeners.add(listener)
  timer ??= setInterval(() => {
    for (const each of [...listeners]) each()
  }, STEP)
  return () => {
    listeners.delete(listener)
    if (listeners.size > 0) return
    clearInterval(timer)
    timer = undefined
  }
}

// Read in steps and never stored: every component of a render sees the same time, and none sees an old one.
const currentStep = () => Math.floor(Date.now() / STEP) * STEP

/**
 * The current time in milliseconds, up to 30 seconds behind the clock; the component renders again as it moves on. Pass
 * it to `labels.formatRelativeTime`.
 */
export function useNow(): number {
  return useSyncExternalStore(subscribe, currentStep, currentStep)
}
