import {useNavigate} from "@tanstack/react-router"
import {type SyntheticEvent, useState} from "react"
import {rpc} from "./rpc.ts"

/** Writes a page, one paragraph per line, and opens it. */
export function WritePage() {
  const navigate = useNavigate()
  const [error, setError] = useState<string>()

  async function save(event: SyntheticEvent<HTMLFormElement>) {
    event.preventDefault()
    const form = new FormData(event.currentTarget)
    const slug = String(form.get("slug"))
    const lines = String(form.get("text")).split("\n").filter(line => line.trim() !== "")
    try {
      await rpc.pages.save({
        slug,
        title: String(form.get("title")),
        body: {blocks: lines.map(text => ({type: "paragraph" as const, runs: [{text}]}))},
      })
      await navigate({to: "/read/$slug", params: {slug}})
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : String(failure))
    }
  }

  return (
    <form onSubmit={save}>
      <h1>Write a page</h1>
      <label>Address <input name="slug" required defaultValue="welcome"/></label>
      <label>Title <input name="title" required maxLength={120}/></label>
      <label>Text <textarea name="text" rows={6}/></label>
      {error && <p role="alert">{error}</p>}
      <button>Save</button>
    </form>
  )
}
