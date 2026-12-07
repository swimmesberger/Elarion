// The help topics: plain data the module owns, written for any application that composes it.
export interface HelpTopic {
  readonly id: string
  readonly title: string
  readonly text: string
}

export const topics: ReadonlyArray<HelpTopic> = [
  {
    id: "navigation",
    title: "Finding your way",
    text: "The sidebar lists the pages of every module this application composes. A page you may not open is not listed.",
  },
  {
    id: "forms",
    title: "Filling in forms",
    text: "A form checks your input as you type and shows the server's answer next to the field it concerns.",
  },
]
