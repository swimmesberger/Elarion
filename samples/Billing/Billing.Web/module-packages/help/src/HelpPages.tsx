// The module's pages. Links inside the module are relative ("./$topic", ".."): it does not know where the application
// hangs it. A link out of the module goes through the shell contract's navigation, untyped, so the module never
// imports the application's router. Styling is semantic tokens and Elarion's components only.
import {Link, useParams} from "@tanstack/react-router"
import {PageHeader} from "@swimmesberger/elarion-ui"
import {ShellLink} from "@swimmesberger/elarion-ui-headless/react"
import {topics} from "./topics.js"

export function TopicsPage() {
  return (
    <section className="max-w-3xl">
      <PageHeader title="Help" description="How this application works."/>
      <ul className="divide-y rounded-lg border">
        {topics.map((topic) => (
          <li key={topic.id}>
            <Link
              to="./$topic"
              params={{topic: topic.id}}
              className="block px-4 py-3 text-sm hover:bg-accent hover:underline hover:underline-offset-4"
            >
              {topic.title}
            </Link>
          </li>
        ))}
      </ul>
    </section>
  )
}

export function TopicPage() {
  // The module's own param. A page of a route factory reads it loosely: its route is made inside the factory.
  const {topic: id} = useParams({strict: false})
  const topic = topics.find((candidate) => candidate.id === id)
  return (
    <section className="max-w-3xl">
      <PageHeader title={topic?.title ?? "Unknown topic"}/>
      <p className="mb-6 text-sm leading-relaxed text-muted-foreground">{topic?.text ?? "There is no such topic."}</p>
      <nav className="flex gap-4 text-sm">
        <Link to=".." className="underline underline-offset-4">All topics</Link>
        <ShellLink to="/" className="underline underline-offset-4">Start page</ShellLink>
      </nav>
    </section>
  )
}
