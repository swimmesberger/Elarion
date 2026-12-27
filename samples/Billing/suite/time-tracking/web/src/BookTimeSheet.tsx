// The module's UI entry: the sheet that books time. The module's own page opens it, and so may a page of the
// application, for a target it already shows (from that target's row, say), and then the sheet does not ask for it. The form is
// Elarion's command form over the module's own client: the generated request schema validates it and marks what is
// required, and a server error lands on its field. A choice among records is a ComboboxField, a day a DateField, a
// duration a DurationField (spec 0045).
import {useEffect, useState, type ReactNode} from "react"
import {
  Button,
  ComboboxField,
  CommandForm,
  DateField,
  DurationField,
  Input,
  Sheet,
  SheetContent,
  SheetDescription,
  SheetHeader,
  SheetTitle,
  SheetTrigger,
  TextareaField,
} from "@swimmesberger/elarion-ui"
import {formatDuration, type ElarionClient} from "@swimmesberger/elarion-ui-headless"
import {useCanCall, useCommand, useCommandForm, useLabels, useList} from "@swimmesberger/elarion-ui-headless/react"
import {useTimeTrackingClient} from "./generated/module-client.js"
import type {RpcMethods} from "./generated/rpc-types.js"

/** A target the sheet books on without asking: its id as the application's booking targets name it, and its name. */
export interface BookingTargetRef {
  readonly id: string
  readonly name: string
}

export interface BookTimeSheetProps {
  /** The target, when the sheet is opened for one; the sheet asks for it otherwise. */
  readonly target?: BookingTargetRef
  /** Whether the sheet is open, when the caller controls it. */
  readonly open?: boolean
  readonly onOpenChange?: (open: boolean) => void
  /** What opens the sheet, when it opens itself. */
  readonly trigger?: ReactNode
}

/** Books time of the signed-in person, on a target and optionally a task of it. */
export function BookTimeSheet({target, open, onOpenChange, trigger}: BookTimeSheetProps) {
  const labels = useLabels()
  const [ownOpen, setOwnOpen] = useState(false)
  const isOpen = open ?? ownOpen
  const setOpen = onOpenChange ?? setOwnOpen
  return (
    <Sheet open={isOpen} onOpenChange={setOpen}>
      {trigger !== undefined && <SheetTrigger asChild>{trigger}</SheetTrigger>}
      <SheetContent className="w-full gap-0 sm:max-w-md">
        <SheetHeader>
          <SheetTitle>
            {target === undefined
              ? labels.t("timeTracking.book.title")
              : labels.t("timeTracking.book.titleFor", {target: target.name})}
          </SheetTitle>
          <SheetDescription>{labels.t("timeTracking.book.description")}</SheetDescription>
        </SheetHeader>
        <div className="overflow-y-auto px-4 pb-6">
          <BookTimeForm target={target} onBooked={() => setOpen(false)}/>
        </div>
      </SheetContent>
    </Sheet>
  )
}

type Client = ElarionClient<RpcMethods>

function BookTimeForm({target, onBooked}: { readonly target: BookingTargetRef | undefined; readonly onBooked: () => void }) {
  const client = useTimeTrackingClient()
  const labels = useLabels()
  const command = useCommand(client, "timeTracking.book", {
    successMessage: (entry) =>
      labels.t("timeTracking.book.booked", {duration: formatDuration(entry.minutes), target: entry.targetName}),
    onSuccess: onBooked,
  })
  const form = useCommandForm(command, {
    initialValues: {
      targetId: target?.id ?? "",
      day: today(),
      minutes: undefined as number | undefined,
      taskId: undefined as number | undefined,
      note: "",
    },
  })
  const targetId = form.values.targetId
  // A task belongs to its target: another target clears it.
  useEffect(() => form.form.setValue("taskId", undefined), [targetId, form.form])
  return (
    <CommandForm form={form} submitLabel={labels.t("timeTracking.book.submit")}>
      {target === undefined && <TargetField client={client}/>}
      <div className="grid grid-cols-2 gap-4">
        <DateField name="day" label="timeTracking.field.day"/>
        <DurationField name="minutes" label="timeTracking.field.duration" placeholder="1:30"/>
      </div>
      {targetId !== "" && (
        // Keyed by the target, so the task list asks again for each target.
        <TaskField
          key={targetId}
          client={client}
          targetId={targetId}
          onAdded={(taskId) => form.form.setValue("taskId", taskId)}
        />
      )}
      <TextareaField name="note" label="timeTracking.field.note"/>
    </CommandForm>
  )
}

type Target = RpcMethods["timeTracking.searchTargets"]["result"]["targets"][number]

// The targets are the application's; the module asks for them through its own operation, which asks the
// application's port on the server.
function TargetField({client}: { readonly client: Client }) {
  const labels = useLabels()
  const targets = useList(client, "timeTracking.searchTargets", {paging: "none", rows: (result) => result.targets})
  return (
    <ComboboxField
      name="targetId"
      label="timeTracking.field.target"
      list={targets}
      search="search"
      option={(target: Target) => ({value: target.id, label: target.name})}
      placeholder={labels.t("timeTracking.field.target.placeholder")}
    />
  )
}

function TaskField({client, targetId, onAdded}: {
  readonly client: Client
  readonly targetId: string
  readonly onAdded: (taskId: number) => void
}) {
  const labels = useLabels()
  const tasks = useList(client, "timeTracking.listTasks", {
    paging: "none",
    params: {targetId},
    rows: (result) => result.tasks,
  })
  const options = tasks.page.rows.map((task) => ({value: String(task.id), label: task.name}))
  return (
    <div className="grid gap-2">
      <ComboboxField name="taskId" label="timeTracking.field.task" options={options}
                     placeholder={labels.t("timeTracking.field.task.none")}/>
      <AddTask client={client} targetId={targetId} onAdded={onAdded}/>
    </div>
  )
}

// A task is added beside the form, not inside it: one form per sheet, and the new task is chosen at once.
function AddTask({client, targetId, onAdded}: {
  readonly client: Client
  readonly targetId: string
  readonly onAdded: (taskId: number) => void
}) {
  const labels = useLabels()
  const [name, setName] = useState("")
  const allowed = useCanCall(client, "timeTracking.addTask")
  const command = useCommand(client, "timeTracking.addTask", {
    successMessage: (task) => labels.t("timeTracking.task.added", {name: task.name}),
    onSuccess: (task) => {
      setName("")
      onAdded(task.id)
    },
  })
  if (!allowed.allowed) return null
  return (
    <div className="flex gap-2">
      <Input
        aria-label={labels.t("timeTracking.task.name")}
        placeholder={labels.t("timeTracking.task.name")}
        value={name}
        onChange={(event) => setName(event.target.value)}
      />
      <Button
        type="button"
        variant="secondary"
        disabled={name.trim() === "" || command.isPending}
        onClick={() => void command.submit({targetId, name: name.trim()})}
      >
        {labels.t("timeTracking.task.add")}
      </Button>
    </div>
  )
}

function today(): string {
  const now = new Date()
  const month = String(now.getMonth() + 1).padStart(2, "0")
  const day = String(now.getDate()).padStart(2, "0")
  return `${now.getFullYear()}-${month}-${day}`
}
