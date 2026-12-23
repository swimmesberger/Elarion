import {getRouteApi, useRouter} from "@tanstack/react-router"
import type {SyntheticEvent} from "react"
import type {RpcMethods} from "./generated/rpc-types.ts"
import {rpc} from "./rpc.ts"

type Block = RpcMethods["pages.get"]["result"]["body"]["blocks"][number]

const route = getRouteApi("/read/$slug")

/** A page with its comments. */
export function ReadPage() {
  const {page, comments} = route.useLoaderData()
  const router = useRouter()

  async function comment(event: SyntheticEvent<HTMLFormElement>) {
    event.preventDefault()
    const form = event.currentTarget
    const text = String(new FormData(form).get("text"))
    await rpc.comments.add({pageSlug: page.slug, body: {blocks: [{type: "paragraph", runs: [{text}]}]}})
    form.reset()
    await router.invalidate()
  }

  return (
    <article>
      <h1>{page.title}</h1>
      {page.body.blocks.map((block, index) => <TextBlock key={index} block={block}/>)}
      <h2>Comments</h2>
      <ul>
        {comments.map(({id, body}) => (
          <li key={id}>{body.blocks.map((block, index) => <TextBlock key={index} block={block}/>)}</li>
        ))}
      </ul>
      <form onSubmit={comment}>
        <label>Comment <input name="text" required/></label>
        <button>Add</button>
      </form>
    </article>
  )
}

function TextBlock({block}: {block: Block}) {
  switch (block.type) {
    case "heading":
      return <h2>{block.text}</h2>
    case "quotation":
      return <blockquote><Runs runs={block.runs}/>{block.source && <cite>{block.source}</cite>}</blockquote>
    case "paragraph":
      return <p><Runs runs={block.runs}/></p>
  }
}

function Runs({runs}: {runs: Extract<Block, {type: "paragraph"}>["runs"]}) {
  return runs.map(({text, style, link}, index) => (
    <span key={index} data-style={style}>{link ? <a href={link}>{text}</a> : text}</span>
  ))
}
