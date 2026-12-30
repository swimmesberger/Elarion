import {useState, type SyntheticEvent} from "react"
import {useMutation, useQuery, useQueryClient} from "@tanstack/react-query"
import {Link} from "@tanstack/react-router"
import {
  Badge, Button, EmptyState, Field, Input, PageHeader, QueryState, RelativeTime, Table, TableBody, TableCell, TableHead,
  TableHeader, TableRow, Textarea,
} from "@swimmesberger/elarion-ui"
import {rpc} from "./rpc.ts"

const EMPTY = {sender: "", subject: "", body: ""}

export function MailsPage() {
  // Drafts appear while one looks: an agent needs a moment after a mail arrived.
  const query = useQuery({queryKey: ["mails"], queryFn: () => rpc.mails.list({}), refetchInterval: 3000})
  return (
    <section className="flex max-w-4xl flex-col gap-8">
      <PageHeader title="Mails" description="What came in, and whether there is an answer."/>
      <QueryState query={query}>
        {({mails}) => mails.length === 0 ? <EmptyState title="No mail yet"/> : (
          <Table>
            <TableHeader>
              <TableRow><TableHead>Subject</TableHead><TableHead>From</TableHead><TableHead>Received</TableHead><TableHead>Answer</TableHead></TableRow>
            </TableHeader>
            <TableBody>
              {mails.map((mail) => (
                <TableRow key={mail.id}>
                  <TableCell><Link to="/mails/$id" params={{id: mail.id}} className="font-medium underline-offset-4 hover:underline">{mail.subject}</Link></TableCell>
                  <TableCell>{mail.sender}</TableCell>
                  <TableCell><RelativeTime value={mail.receivedAt}/></TableCell>
                  <TableCell>{mail.sentAt ? <Badge>Sent</Badge> : mail.hasDraft ? <Badge variant="secondary">Draft</Badge> : "–"}</TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        )}
      </QueryState>
      <ReceiveForm/>
    </section>
  )
}

/** Stands for the mail server: it puts a mail into the inbox. */
function ReceiveForm() {
  const queries = useQueryClient()
  const [mail, setMail] = useState(EMPTY)
  const receive = useMutation({
    mutationFn: () => rpc.mails.receive(mail),
    onSuccess: () => {
      setMail(EMPTY)
      return queries.invalidateQueries({queryKey: ["mails"]})
    },
  })
  const submit = (event: SyntheticEvent) => {
    event.preventDefault()
    receive.mutate()
  }
  const change = (part: keyof typeof EMPTY) => (event: { target: { value: string } }) => setMail({...mail, [part]: event.target.value})
  return (
    <form onSubmit={submit} className="flex flex-col gap-3 rounded-lg border p-4">
      <h2 className="font-medium">Let a mail arrive</h2>
      <Field label="From">{(control) => <Input {...control} required type="email" value={mail.sender} onChange={change("sender")}/>}</Field>
      <Field label="Subject">{(control) => <Input {...control} required maxLength={200} value={mail.subject} onChange={change("subject")}/>}</Field>
      <Field label="Text">{(control) => <Textarea {...control} required value={mail.body} onChange={change("body")}/>}</Field>
      {receive.error && <p role="alert" className="text-sm text-destructive">{receive.error.message}</p>}
      <Button type="submit" className="self-start" disabled={receive.isPending}>Receive</Button>
    </form>
  )
}
