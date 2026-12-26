// Copying a text, also where the browser offers scripts no clipboard (spec 0112).

/**
 * Copies `text` to the clipboard; resolves to whether it was copied.
 *
 * Browsers offer `navigator.clipboard` on `https` and on localhost only. Elsewhere the text is selected in a field
 * nobody sees and the browser's copy command runs, which works while the person's click or key press is handled.
 *
 * `near` is the element that field goes into. Inside a dialog or an open menu it must be one of theirs: they take the
 * focus back from anything outside, and the copy command copies nothing without it. A control passes its own parent.
 */
export async function copyText(text: string, near?: Element | null): Promise<boolean> {
  if (globalThis.navigator?.clipboard !== undefined) {
    try {
      await navigator.clipboard.writeText(text)
      return true
    } catch {
      // Refused (a permissions policy, a document without the focus): the copy command may still work.
    }
  }
  return copyWithCommand(text, near ?? document.body)
}

function copyWithCommand(text: string, parent: Element): boolean {
  const focused = document.activeElement
  const field = document.createElement("textarea")
  field.value = text
  field.readOnly = true
  field.tabIndex = -1
  field.setAttribute("aria-hidden", "true")
  // Transparent at the top of the screen: outside of it, the focus would scroll the dialog or the page.
  Object.assign(field.style, {position: "fixed", top: "0", left: "0", width: "1px", height: "1px", opacity: "0"})
  parent.append(field)
  try {
    field.focus({preventScroll: true})
    field.select()
    return document.execCommand("copy")
  } catch {
    return false
  } finally {
    field.remove()
    if (focused instanceof HTMLElement) focused.focus({preventScroll: true})
  }
}
