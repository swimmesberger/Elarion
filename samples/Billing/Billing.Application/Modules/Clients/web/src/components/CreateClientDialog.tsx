import {useState} from "react"
import {useCommand, useCommandForm} from "@swimmesberger/elarion-ui-headless/react"
import {
  Button,
  CommandForm,
  Dialog,
  DialogContent,
  DialogHeader,
  DialogTitle,
  DialogTrigger,
  TextField,
} from "@swimmesberger/elarion-ui"
import {useClientsClient} from "../generated/module-client.js"

export function CreateClientDialog() {
  const [open, setOpen] = useState(false)
  // The command validates against the generated request schema, marks the required fields, sends, makes the
  // clients list stale and notifies; a validation error from the server lands on its field.
  const client = useClientsClient()
  const command = useCommand(client, "clients.create", {
    successMessage: (result) => `Created client ${result.number}`,
    onSuccess: () => setOpen(false),
  })
  const form = useCommandForm(command, {initialValues: {name: "", email: ""}})

  // The button follows the method's requirements, the same ones the handler enforces.
  if (!command.allowed.allowed) return null
  return (
    <Dialog open={open} onOpenChange={setOpen}>
      <DialogTrigger asChild>
        <Button>New client</Button>
      </DialogTrigger>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>New client</DialogTitle>
        </DialogHeader>
        <CommandForm form={form} submitLabel="Create">
          <TextField name="name" label="Name" autoComplete="off"/>
          <TextField name="email" label="Email" type="email" autoComplete="off"/>
        </CommandForm>
      </DialogContent>
    </Dialog>
  )
}
