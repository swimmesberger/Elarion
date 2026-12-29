// A long text in a short place.

/** A text in one line, cut at `max` characters with an ellipsis: an error's message in a table. */
export function shorten(text: string, max = 80): string {
  const single = text.replace(/\s+/g, " ").trim()
  return single.length <= max ? single : `${single.slice(0, max - 1)}…`
}
