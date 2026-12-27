// A release from the three files a build made. The manifest goes to the server as its text, unchanged: it is what was signed.
import {useState, type FormEvent} from "react"
import {
  Alert, Button, Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle, ErrorState, Field, Input,
} from "@swimmesberger/elarion-ui"
import {useCommand, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useDeviceUpdatesClient} from "./generated/module-client.js"
import {updatesErrorText} from "./errors.js"

export function AddReleaseDialog({open, onOpenChange}: { readonly open: boolean; readonly onOpenChange: (open: boolean) => void }) {
  const labels = useLabels()
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>{labels.t("deviceUpdates.add.open")}</DialogTitle>
          <DialogDescription>{labels.t("deviceUpdates.add.description")}</DialogDescription>
        </DialogHeader>
        <Form onClose={() => onOpenChange(false)}/>
      </DialogContent>
    </Dialog>
  )
}

/** What the server takes at most, in bytes: a manifest of 4 KB, and an ECDSA signature, of which none is longer. */
const MAX_MANIFEST = 4 * 1024
const MAX_SIGNATURE = 256

type Part = "image" | "manifest" | "signature"

// Mounted while the dialog is open, so the files and what failed are gone the next time.
function Form({onClose}: { readonly onClose: () => void }) {
  const labels = useLabels()
  const add = useCommand(useDeviceUpdatesClient(), "deviceUpdates.releases.add", {notifyErrors: false, onSuccess: onClose})
  const [files, setFiles] = useState<Partial<Record<Part, File>>>({})
  const [problem, setProblem] = useState<string | undefined>(undefined)
  const {image, manifest, signature} = files
  const submit = async (event: FormEvent) => {
    event.preventDefault()
    if (image === undefined || manifest === undefined || signature === undefined) return
    setProblem(undefined)
    // A manifest and a signature are small; the wrong file may be the image itself, or gone since it was chosen.
    if (manifest.size > MAX_MANIFEST) return setProblem("deviceUpdates.add.manifestTooLarge")
    if (signature.size > MAX_SIGNATURE) return setProblem("deviceUpdates.add.signatureTooLarge")
    let read
    try {
      read = {manifest: await manifest.text(), signature: await base64(signature)}
    } catch {
      return setProblem("deviceUpdates.add.unreadable")
    }
    await add.submit({...read, image})
  }
  const file = (part: Part, accept?: string) => (
    <Field label={`deviceUpdates.add.${part}`} required>
      {(control) => (
        <Input
          {...control}
          type="file"
          accept={accept}
          onChange={(event) => {
            const chosen = event.target.files?.[0]
            setProblem(undefined)
            setFiles((current) => ({...current, [part]: chosen}))
          }}
        />
      )}
    </Field>
  )
  return (
    <form onSubmit={(event) => void submit(event)} className="flex flex-col gap-4">
      {file("image")}
      {file("manifest", ".json,application/json")}
      {file("signature")}
      {problem !== undefined && <Alert role="alert" variant="destructive" title={labels.t(problem)}/>}
      {problem === undefined && add.error !== undefined && <ErrorState compact error={add.error} message={updatesErrorText(add.error)}/>}
      <DialogFooter>
        <Button type="button" variant="outline" onClick={onClose}>{labels.t("deviceUpdates.cancel")}</Button>
        <Button type="submit" disabled={add.isPending || image === undefined || manifest === undefined || signature === undefined}>
          {labels.t("deviceUpdates.add.submit")}
        </Button>
      </DialogFooter>
    </form>
  )
}

async function base64(file: File): Promise<string> {
  return btoa(String.fromCharCode(...new Uint8Array(await file.arrayBuffer())))
}
