// useCommand and useCommandForm: one command over the client, its decisions and previews, and the form that sends
// it. A success invalidates the queries the schema says the method makes stale; a failure a form cannot show on
// its fields is notified through the shell.
import {useCallback, useEffect, useMemo, useRef, useState, useSyncExternalStore, type FormEvent} from "react"
import {useQueryClient} from "@tanstack/react-query"
import type {CallDecision} from "@swimmesberger/elarion-contributions"
import {paramsSchemaOf, type ElarionClient, type MethodMap, type MethodName, type ParamsOf, type ResultOf} from "../client.js"
import {createCommand, type Command, type CommandOutcome, type CommandSnapshot, type DecisionAnswer} from "../command.js"
import {createForm, visibleClientError, type Form} from "../form.js"
import {decideCall} from "../gating.js"
import {errorLabelKeys} from "../labels.js"
import type {StandardSchemaLike} from "../schema.js"
import {useShell, type Shell} from "./shell.js"
import type {ErrorView} from "../errors.js"

/** Options of {@link useCommand}. */
export interface UseCommandOptions<P, R> {
  /** A previewable command (ADR-0104): `submit` previews, `commit` applies what was previewed. */
  readonly preview?: boolean
  /** False keeps the queries the method makes stale; further query keys to invalidate otherwise. */
  readonly invalidate?: false | { readonly also?: readonly (readonly unknown[])[] }
  /** A notification on success: a label key or text, or a function of the result. */
  readonly successMessage?: string | ((result: R, params: P) => string)
  /** Notify a failure through the shell (not a validation error, which the form shows). Defaults to true. */
  readonly notifyErrors?: boolean
  readonly onSuccess?: (result: R, params: P) => void | Promise<void>
  readonly onError?: (error: ErrorView, params: P) => void
}

/** A command's state and what a page does with it. */
export interface CommandHandle<P, R> extends CommandSnapshot<P, R> {
  readonly method: string
  readonly command: Command<P, R>
  /** The request schema, for client validation and required marks. */
  readonly schema: StandardSchemaLike | undefined
  readonly isPending: boolean
  /** Whether the caller may call the method, from its requirements. */
  readonly allowed: CallDecision
  submit(params: P): Promise<CommandOutcome<R>>
  answer(answer: DecisionAnswer): void
  cancelDecision(): void
  commit(): Promise<CommandOutcome<R>>
  discardPreview(): void
  clearFieldError(path: string): void
  reset(): void
}

/** One command over `method`. */
export function useCommand<M extends MethodMap<M>, K extends MethodName<M>>(
  client: ElarionClient<M>,
  method: K,
  options: UseCommandOptions<ParamsOf<M, K>, ResultOf<M, K>> = {}
): CommandHandle<ParamsOf<M, K>, ResultOf<M, K>> {
  type P = ParamsOf<M, K>
  type R = ResultOf<M, K>
  const shell = useShell()
  const queryClient = useQueryClient()
  // The latest options and shell, read when a call settles, so the store is created once.
  const latest = useRef({options, shell, client})
  latest.current = {options, shell, client}

  const preview = options.preview === true
  const command = useMemo(
    () =>
      createCommand<P, R>({
        send: (params, callOptions) => client.call(method, params, callOptions),
        decisionQuestion: client.decisionQuestion === undefined
          ? undefined
          : (error) => client.decisionQuestion?.(method as never, error),
        preview,
        async onSuccess(result, params) {
          const current = latest.current
          const invalidate = current.options.invalidate
          if (invalidate !== false) {
            const keys = [
              ...(current.client.invalidatedBy?.(method) ?? []).map((query) => [query]),
              ...(invalidate?.also ?? []),
            ]
            await Promise.all(keys.map((queryKey) => queryClient.invalidateQueries({queryKey})))
          }
          notifySuccess(current.shell, current.options.successMessage, result, params)
          await current.options.onSuccess?.(result, params)
        },
        onError(error, params) {
          const current = latest.current
          if (current.options.notifyErrors !== false) notifyError(current.shell, error)
          current.options.onError?.(error, params)
        },
      }),
    [client, method, preview, queryClient]
  )
  const snapshot = useSyncExternalStore(command.subscribe, command.getSnapshot, command.getSnapshot)

  return {
    ...snapshot,
    method,
    command,
    schema: paramsSchemaOf(client, method),
    isPending: snapshot.status === "pending",
    allowed: decideCall(client, method, shell.capabilities),
    submit: command.submit,
    answer: command.answer,
    cancelDecision: command.cancelDecision,
    commit: command.commit,
    discardPreview: command.discardPreview,
    clearFieldError: command.clearFieldError,
    reset: command.reset,
  }
}

function notifySuccess<P, R>(shell: Shell, message: UseCommandOptions<P, R>["successMessage"], result: R, params: P): void {
  if (message === undefined) return
  const text = typeof message === "function" ? message(result, params) : message
  shell.notify({kind: "success", title: shell.labels.t(text)})
}

function notifyError(shell: Shell, error: ErrorView): void {
  const keys = errorLabelKeys(error)
  const title = shell.labels.t(keys.title)
  let description = error.message
  if (error.kind === "internal" && error.reference !== undefined) {
    description = shell.labels.t("elarion.error.internal.reference", {reference: error.reference})
  } else if (error.kind === "contract_mismatch") {
    // The message names an operation or the member of an answer; what the person needs is whether it was carried out.
    description = shell.labels.t(keys.description)
  }
  shell.notify({kind: "error", title, description})
}

/** One field of a command form, as an input binds it. */
export interface FieldBinding {
  /** The field's path, also its id within the form. */
  readonly name: string
  readonly value: unknown
  /** The message the field shows now: the client's once it was left, else the server's. */
  readonly error: string | undefined
  readonly invalid: boolean
  /** Required by the request schema (ADR-0082: not nullable). */
  readonly required: boolean
  onChange(value: unknown): void
  onBlur(): void
}

/** Options of {@link useCommandForm}. */
export interface UseCommandFormOptions<V> {
  readonly initialValues: V
  /** Back to the initial values after a success. Defaults to true. */
  readonly resetOnSuccess?: boolean
}

/** A command's form: its values, its fields, and the submit that validates and sends it. */
export interface CommandFormHandle<V> {
  readonly form: Form<V>
  readonly values: V
  /** Messages that belong to no field: the client's once submitted, and the server's. */
  readonly formErrors: readonly string[]
  readonly submitted: boolean
  readonly isSubmitting: boolean
  field(path: string): FieldBinding
  /** Validates and sends; for a `<form onSubmit>`. Undefined when the values did not pass. */
  submit(event?: FormEvent): Promise<CommandOutcome<unknown> | undefined>
  reset(values?: V): void
}

/** The form of `command`: client validation from its request schema, its errors on their fields. */
export function useCommandForm<V extends ParamsLike<P>, P, R>(
  command: CommandHandle<P, R>,
  options: UseCommandFormOptions<V>
): CommandFormHandle<V> {
  // Read at each validation, so a form that is open when the locale changes words its next messages in the new one.
  const shell = useShell()
  const labels = useRef(shell.labels)
  labels.current = shell.labels
  const [form] = useState(() =>
    createForm<V>({initialValues: options.initialValues, schema: command.schema, labels: () => labels.current}))
  const snapshot = useSyncExternalStore(form.subscribe, form.getSnapshot, form.getSnapshot)
  const resetOnSuccess = options.resetOnSuccess ?? true
  const store = command.command

  const field = useCallback(
    (path: string): FieldBinding => {
      const error = visibleClientError(snapshot, path) ?? command.fieldErrors[path]?.[0]
      return {
        name: path,
        value: form.getValue(path),
        error,
        invalid: error !== undefined,
        required: snapshot.required.has(path),
        onChange(value) {
          form.setValue(path, value)
          store.clearFieldError(path)
        },
        onBlur: () => form.touch(path),
      }
    },
    [snapshot, command.fieldErrors, form, store]
  )

  const submit = useCallback(
    async (event?: FormEvent) => {
      event?.preventDefault()
      if (!(await form.validate())) return undefined
      const outcome = await store.submit(form.getSnapshot().values as unknown as P)
      if (outcome.status === "succeeded" && resetOnSuccess) form.reset()
      return outcome as CommandOutcome<unknown>
    },
    [form, store, resetOnSuccess]
  )

  // A form that is thrown away mid-decision leaves no question open.
  useEffect(() => () => store.cancelDecision(), [store])

  const clientFormErrors = snapshot.submitted ? snapshot.errors[""] ?? [] : []
  return {
    form,
    values: snapshot.values,
    formErrors: [...clientFormErrors, ...command.formErrors],
    submitted: snapshot.submitted,
    isSubmitting: command.status === "pending",
    field,
    submit,
    reset: form.reset,
  }
}

// The form's values are the command's params, possibly not yet complete while the person types.
type ParamsLike<P> = P extends object ? Partial<P> | P : P
