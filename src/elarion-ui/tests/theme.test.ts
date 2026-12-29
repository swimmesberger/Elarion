/// <reference types="vite/client"/>
// The default tones can be read: jsdom has no colours, so the contrast is computed from theme.css (WCAG 2, 1.4.3).
import {describe, expect, it} from "vitest"
import css from "../theme.css?raw"

type Rgb = readonly [number, number, number]

function token(selector: string, name: string): Rgb {
  const block = css.slice(css.indexOf(`  ${selector} {`))
  const match = new RegExp(`--${name}: oklch\\(([\\d.]+) ([\\d.]+) ([\\d.]+)\\)`).exec(block.slice(0, block.indexOf("\n  }")))
  if (match === null) throw new Error(`${selector} has no --${name}`)
  return toLinear(Number(match[1]), Number(match[2]), Number(match[3]))
}

function toLinear(lightness: number, chroma: number, hue: number): Rgb {
  const a = chroma * Math.cos((hue * Math.PI) / 180)
  const b = chroma * Math.sin((hue * Math.PI) / 180)
  const l = (lightness + 0.3963377774 * a + 0.2158037573 * b) ** 3
  const m = (lightness - 0.1055613458 * a - 0.0638541728 * b) ** 3
  const s = (lightness - 0.0894841775 * a - 1.291485548 * b) ** 3
  const clamp = (value: number) => Math.max(0, Math.min(1, value))
  return [
    clamp(4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s),
    clamp(-1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s),
    clamp(-0.0041960863 * l - 0.7034186147 * m + 1.707614701 * s),
  ]
}

const encode = (value: number) => (value <= 0.0031308 ? 12.92 * value : 1.055 * value ** (1 / 2.4) - 0.055)
const decode = (value: number) => (value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4)
const tint = (tone: Rgb, on: Rgb) => tone.map((value, index) => decode(encode(value) * 0.1 + encode(on[index]!) * 0.9)) as unknown as Rgb
const luminance = ([r, g, b]: Rgb) => 0.2126 * r + 0.7152 * g + 0.0722 * b

function contrast(one: Rgb, other: Rgb): number {
  const [dark, light] = [luminance(one), luminance(other)].sort((x, y) => x - y) as [number, number]
  return (light + 0.05) / (dark + 0.05)
}

// The browser draws the icon of a date field, a scroll bar and the list of a select itself, by the colour scheme.
it.each([[":root", "light"], [".dark", "dark"]])("the browser draws its own parts of %s for a %s page", (selector, scheme) => {
  const block = css.slice(css.indexOf(`  ${selector} {`))
  expect(block.slice(0, block.indexOf("\n  }"))).toContain(`color-scheme: ${scheme};`)
})

describe.each([":root", ".dark"])("the tones of %s", (selector) => {
  it.each(["success", "warning"])("--%s can be read on the page, on a card and on its own tint", (name) => {
    const tone = token(selector, name)
    for (const surface of ["background", "card"]) {
      const on = token(selector, surface)
      expect(contrast(tone, on)).toBeGreaterThanOrEqual(4.5)
      expect(contrast(tone, tint(tone, on))).toBeGreaterThanOrEqual(4.5)
    }
  })

  it("are colours of Tailwind", () => {
    expect(css).toContain("--color-success: var(--success);")
    expect(css).toContain("--color-warning: var(--warning);")
  })
})
