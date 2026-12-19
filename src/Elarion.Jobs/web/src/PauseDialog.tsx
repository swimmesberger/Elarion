// The question a pause asks: a note that says why and until when, shown with the pause to every operator.
import {useState, type FormEvent} from "react"
import {Button, Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle, Label, Textarea} from "@swimmesberger/elarion-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"

export function PauseDialog({title, description, open, onOpenChange, onPause, pending}: {
  readonly title: string
  readonly description: string
  readonly open: boolean
  readonly onOpenChange: (open: boolean) => void
  readonly onPause: (note: string | null) => void
  readonly pending: boolean
}) {
  const labels = useLabels()
  const [note, setNote] = useState("")
  const submit = (event: FormEvent) => {
    event.preventDefault()
    onPause(note.trim() === "" ? null : note.trim())
  }
  return (
    <Dialog open={open} onOpenChange={(next) => {
      if (!next) setNote("")
      onOpenChange(next)
    }}>
      <DialogContent>
        <form onSubmit={submit} className="flex flex-col gap-4">
          <DialogHeader>
            <DialogTitle>{title}</DialogTitle>
            <DialogDescription>{description}</DialogDescription>
          </DialogHeader>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="jobs-pause-note">{labels.t("jobs.pause.note")}</Label>
            <Textarea id="jobs-pause-note" value={note} maxLength={1000} placeholder={labels.t("jobs.pause.note.placeholder")}
                      onChange={(event) => setNote(event.target.value)}/>
          </div>
          <DialogFooter>
            <Button type="button" variant="outline" onClick={() => onOpenChange(false)}>{labels.t("elarion.action.cancel")}</Button>
            <Button type="submit" disabled={pending}>{labels.t("jobs.pause.submit")}</Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  )
}
