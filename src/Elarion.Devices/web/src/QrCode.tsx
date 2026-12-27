// A QR code as one path of an SVG. It is black on white in every theme: a scanner needs the contrast and the quiet zone.
import {useMemo} from "react"
import {encode} from "uqr"
import {cn} from "@swimmesberger/elarion-ui"

export function QrCode({text, label, className}: { readonly text: string; readonly label: string; readonly className?: string }) {
  const {size, path} = useMemo(() => {
    const code = encode(text, {ecc: "M", border: 4})
    const path = code.data
      .flatMap((row, y) => row.map((dark, x) => (dark ? `M${x} ${y}h1v1h-1z` : "")))
      .join("")
    return {size: code.size, path}
  }, [text])
  return (
    <svg role="img" aria-label={label} viewBox={`0 0 ${size} ${size}`} shapeRendering="crispEdges" className={cn("rounded-md border", className)}>
      <rect width={size} height={size} fill="#fff"/>
      <path d={path} fill="#000"/>
    </svg>
  )
}
