// Which parts of a text a search matched. It folds as the database function `elarion_search_text` does (spec 0166),
// so what is marked is what was found; tests/search-text.json holds the cases both sides answer.

/** A piece of a text, and whether a search matched it. */
export interface TextPart {
  readonly text: string
  readonly match: boolean
}

/**
 * Splits `text` into the parts a search for `typed` matched and the parts between them. The parts joined are the text,
 * unchanged; they are text and never markup, so render each as text. A similar hit may match nowhere: then the whole
 * text is one part without a match.
 */
export function matchedParts(text: string, typed: string): readonly TextPart[] {
  // The folded letters of the text, and for each the index it came from.
  const letters: string[] = []
  const from: number[] = []
  let index = 0
  for (const char of text) {
    for (const letter of fold(char)) {
      letters.push(letter)
      from.push(index)
    }
    index += char.length
  }
  from.push(text.length)
  const folded = letters.join("")

  const marked = new Array<boolean>(text.length).fill(false)
  for (const typedWord of typed.split(/\s+/)) {
    // As the server does: a word with signs in it ("example.com") is found as a whole, one or two characters count at
    // the start of a word only, and an e after a, o or u is optional.
    const word = fold(typedWord).trim()
    if (word === "") continue
    const wanted = word.replace(/([aou])e?/g, "$1e?").replace(/ +/g, " +")
    const pattern = new RegExp((word.length < 3 ? "(?<![^ ])" : "") + wanted, "g")
    for (const found of folded.matchAll(pattern)) {
      marked.fill(true, from[found.index], from[found.index + found[0].length])
    }
  }

  const parts: { text: string; match: boolean }[] = []
  for (let i = 0; i < text.length; i++) {
    const last = parts.at(-1)
    if (last !== undefined && last.match === marked[i]) last.text += text[i]
    else parts.push({text: text[i]!, match: marked[i]!})
  }
  return parts
}

// Letters without a decomposition that the function replaces one by one.
const ALIKE: Readonly<Record<string, string>> = {
  ß: "ss", ø: "o", ł: "l", đ: "d", ð: "d", ı: "i", ς: "σ", æ: "ae", œ: "oe", þ: "th",
}

// Lower case, no accents, a space for whatever is no letter or digit.
function fold(text: string): string {
  return text
    .normalize("NFD")
    .replace(/[\u0300-\u036f]/g, "")
    .toLowerCase()
    .replace(/[ßøłđðıςæœþ]/g, (letter) => ALIKE[letter]!)
    .replace(/[^\p{L}\p{N}]/gu, " ")
}
