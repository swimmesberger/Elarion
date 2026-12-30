import {useState} from "react"
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query"
import {Button, Field, PageHeader, QueryState, RelatedLinks, RelativeTime, Textarea} from "@swimmesberger/elarion-ui"
import {rpc} from "./rpc.ts"

export function MailPage({id}: { readonly id: string }) {
  const query = useQuery({
    queryKey: ["mails", id], queryFn: () => rpc.mails.get({id}),
    // Until somebody wrote an answer; after that a refetch would only disturb whoever edits it.
    refetchInterval: ({state}) => state.data?.draft ? false : 3000,
  })
  return (
    <section className="max-w-3xl">
      <QueryState query={query}>
        {(mail) => (
          <div className="flex flex-col gap-6">
            <PageHeader title={mail.subject} description={`From ${mail.sender}`}/>
            <p className="whitespace-pre-wrap">{mail.body}</p>
            <Answer key={mail.draft?.writtenAt ?? "none"} id={id} draft={mail.draft ?? undefined}/>
            <RelatedLinks resource="drafts" id={id}/>
          </div>
        )}
      </QueryState>
    </section>
  )
}

type Draft = NonNullable<Awaited<ReturnType<typeof rpc.mails.get>>["draft"]>

function Answer({id, draft}: { readonly id: string; readonly draft: Draft | undefined }) {
  const queries = useQueryClient()
  const [text, setText] = useState(draft?.text ?? "")
  const reload = () => queries.invalidateQueries({queryKey: ["mails"]})
  const write = useMutation({mutationFn: () => rpc.drafts.write({mailId: id, text}), onSuccess: reload})
  const send = useMutation({mutationFn: () => rpc.drafts.send({mailId: id}), onSuccess: reload})
  const error = write.error ?? send.error
  if (draft?.sentAt) return <><h2 className="font-medium">Sent <RelativeTime value={draft.sentAt}/></h2><p className="whitespace-pre-wrap">{draft.text}</p></>
  const isChanged = text !== (draft?.text ?? "")
  return (
    <div className="flex flex-col gap-3 rounded-lg border p-4">
      <Field label={draft ? "Draft of the answer" : "Answer"} description={draft && `Written by ${draft.writtenBy}`}>
        {(control) => <Textarea {...control} rows={8} value={text} onChange={(event) => setText(event.target.value)}/>}
      </Field>
      {error && <p role="alert" className="text-sm text-destructive">{error.message}</p>}
      <div className="flex gap-2">
        <Button type="button" variant="outline" disabled={!isChanged || text === "" || write.isPending} onClick={() => write.mutate()}>Save the draft</Button>
        <Button type="button" disabled={!draft || isChanged || send.isPending} onClick={() => send.mutate()}>Send</Button>
      </div>
    </div>
  )
}
