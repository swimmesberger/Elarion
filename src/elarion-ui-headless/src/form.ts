// The state of a command's form: its values (the command's params), which fields the person has left, and the
// client validation messages from the generated request schema. A framework-free store like the command's; the
// React hook joins the two, so a field shows its client message once it was left or the form submitted, and the
// server's message for it until the person changes it.
import type {Labels} from "./labels.js"
import {getPath, requiredMembers, setPath, validateWithSchema, type FieldErrors, type StandardSchemaLike} from "./schema.js"

/** What a form shows. */
export interface FormSnapshot<V> {
  readonly values: V
  /** The fields the person has left. */
  readonly touched: ReadonlySet<string>
  /** Client validation messages by field path; `""` holds the ones for the whole request. */
  readonly errors: FieldErrors
  /** Whether a submit was tried; every message shows from then on. */
  readonly submitted: boolean
  /** The required members, from the schema's nullability. */
  readonly required: ReadonlySet<string>
}

/** Options of {@link createForm}. */
export interface FormOptions<V> {
  readonly initialValues: V
  /** The request schema; without one, nothing is validated on the client and nothing is marked required. */
  readonly schema?: StandardSchemaLike
  /** The labels that word the client validation messages, read at each validation; the schema's own texts without. */
  readonly labels?: () => Labels
}

/** A form's store. */
export interface Form<V> {
  getSnapshot(): FormSnapshot<V>
  subscribe(listener: () => void): () => void
  /** The value at a path (`name`, `address.street`, `items[0].name`). */
  getValue(path: string): unknown
  /** Sets the value at a path; validates again when the field shows its messages. */
  setValue(path: string, value: unknown): void
  /** Marks a field as left and validates. */
  touch(path: string): void
  /** Validates every field and marks the form submitted; true when the values pass. */
  validate(): Promise<boolean>
  /** Back to the initial values, or to `values`. */
  reset(values?: V): void
  /** The request schema the form validates against. */
  readonly schema: StandardSchemaLike | undefined
  /**
   * Puts a message on a field that its control found (text that is no date) or takes it away with `undefined`. It
   * shows like a client validation message and keeps the form from validating until it is taken away.
   */
  setIssue(path: string, message: string | undefined): void
}

/** Creates a form's store. */
export function createForm<V>(options: FormOptions<V>): Form<V> {
  const required = options.schema === undefined ? new Set<string>() : requiredMembers(options.schema)
  let snapshot: FormSnapshot<V> = {
    values: options.initialValues,
    touched: new Set(),
    errors: {},
    submitted: false,
    required,
  }
  const listeners = new Set<() => void>()
  let validation = 0

  const set = (next: Partial<FormSnapshot<V>>) => {
    snapshot = {...snapshot, ...next}
    for (const listener of [...listeners]) listener()
  }

  // Messages from the controls, by path; they come before the schema's messages for the same field.
  const issues = new Map<string, string>()
  let schemaErrors: FieldErrors = {}
  const merged = (errors: FieldErrors): FieldErrors => {
    if (issues.size === 0) return errors
    const all: Record<string, readonly string[]> = {...errors}
    for (const [path, message] of issues) all[path] = [message, ...(errors[path] ?? [])]
    return all
  }

  async function runValidation(): Promise<FieldErrors> {
    if (options.schema === undefined) {
      const errors = merged({})
      set({errors})
      return errors
    }
    const token = ++validation
    const errors = await validateWithSchema(options.schema, snapshot.values, options.labels?.())
    // A later change started a newer validation; its result wins.
    if (token === validation) {
      schemaErrors = errors
      set({errors: merged(errors)})
    }
    return merged(errors)
  }

  return {
    getSnapshot: () => snapshot,
    subscribe(listener) {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
    getValue: (path) => getPath(snapshot.values, path),
    setValue(path, value) {
      set({values: setPath(snapshot.values, path, value)})
      if (snapshot.submitted || snapshot.touched.has(path)) void runValidation()
    },
    touch(path) {
      if (!snapshot.touched.has(path)) set({touched: new Set([...snapshot.touched, path])})
      void runValidation()
    },
    async validate() {
      set({submitted: true})
      const errors = await runValidation()
      return Object.keys(errors).length === 0
    },
    reset(values) {
      validation++
      issues.clear()
      schemaErrors = {}
      set({values: values ?? options.initialValues, touched: new Set(), errors: {}, submitted: false})
    },
    schema: options.schema,
    setIssue(path, message) {
      if (message === undefined ? !issues.has(path) : issues.get(path) === message) return
      if (message === undefined) issues.delete(path)
      else issues.set(path, message)
      set({errors: merged(schemaErrors)})
    },
  }
}

/** The client message a field shows now: once it was left or the form submitted. */
export function visibleClientError(snapshot: FormSnapshot<unknown>, path: string): string | undefined {
  if (!snapshot.submitted && !snapshot.touched.has(path)) return undefined
  return snapshot.errors[path]?.[0]
}
