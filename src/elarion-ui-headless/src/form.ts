// The state of a command's form: its values (the command's params), which fields the person has left, and the
// client validation messages from the generated request schema. A framework-free store like the command's; the
// React hook joins the two, so a field shows its client message once it was left or the form submitted, and the
// server's message for it until the person changes it.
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

  async function runValidation(): Promise<FieldErrors> {
    if (options.schema === undefined) return {}
    const token = ++validation
    const errors = await validateWithSchema(options.schema, snapshot.values)
    // A later change started a newer validation; its result wins.
    if (token === validation) set({errors})
    return errors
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
      set({values: values ?? options.initialValues, touched: new Set(), errors: {}, submitted: false})
    },
  }
}

/** The client message a field shows now: once it was left or the form submitted. */
export function visibleClientError(snapshot: FormSnapshot<unknown>, path: string): string | undefined {
  if (!snapshot.submitted && !snapshot.touched.has(path)) return undefined
  return snapshot.errors[path]?.[0]
}
