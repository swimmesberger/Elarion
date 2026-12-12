// The module's labels, in its own namespace (packaged modules, section 8.6). The application merges them into its
// shell's labels and may override any key for its own wording, without touching the module.
export const labels = {
  "timeTracking.nav.time": "Time",
  "timeTracking.page.title": "Time",
  "timeTracking.page.description": "The time you booked, newest day first.",
  "timeTracking.table.label": "Time entries",
  "timeTracking.table.empty": "No time booked yet.",
  "timeTracking.column.day": "Day",
  "timeTracking.column.target": "Booked on",
  "timeTracking.column.task": "Task",
  "timeTracking.column.duration": "Duration",
  "timeTracking.column.note": "Note",
  "timeTracking.book.open": "Book time",
  "timeTracking.book.title": "Book time",
  "timeTracking.book.titleFor": "Book time on {target}",
  "timeTracking.book.description": "The time is booked in your name.",
  "timeTracking.book.submit": "Book",
  "timeTracking.book.booked": "Booked {duration} on {target}",
  "timeTracking.field.target": "Booked on",
  "timeTracking.field.target.placeholder": "Search…",
  "timeTracking.field.day": "Day",
  "timeTracking.field.duration": "Duration",
  "timeTracking.field.task": "Task",
  "timeTracking.field.task.none": "No task",
  "timeTracking.field.note": "Note",
  "timeTracking.task.name": "New task",
  "timeTracking.task.add": "Add",
  "timeTracking.task.added": "Added the task {name}",
} as const satisfies Readonly<Record<string, string>>

/** A key of the module's labels. */
export type TimeTrackingLabel = keyof typeof labels
