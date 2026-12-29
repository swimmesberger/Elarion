// The state of one command: pending, success, an error by kind with its field errors, a decision the server asks
// (ADR-0101) and its answer, a preview (ADR-0104) and the commit of what was previewed. A framework-free store
// with `subscribe` and `getSnapshot`, so React reads it with useSyncExternalStore and any other view framework
// with its own primitive.
import {classifyError, isPreviewChanged, type ErrorView} from "./errors.js"
import type {CallOptions, DecisionQuestionLike} from "./client.js"
import type {FieldErrors} from "./schema.js"

/** Where a command is. */
export type CommandStatus = "idle" | "pending" | "deciding" | "previewed" | "succeeded" | "failed"

/** A decision the server asked; answer it with {@link Command.answer} or decline with {@link Command.cancelDecision}. */
export interface PendingDecision {
  readonly code: string
  readonly message: string
  /** The declared options; empty for a plain confirmation. */
  readonly options: readonly string[]
  /** Whether the answer is one option per item key (the keys are in `data`). */
  readonly perItem: boolean
  readonly data: unknown
}

/** One answer to a decision: an option, or for a per-item decision an option per item key; undefined confirms. */
export type DecisionAnswer = string | Readonly<Record<string, string>> | undefined

/** A previewed outcome waiting for its commit. */
export interface PreviewState<R> {
  readonly outcome: R
  /** True when the commit was refused because the outcome changed; `outcome` is then the new one. */
  readonly changed: boolean
}

/** What a command shows. */
export interface CommandSnapshot<P, R> {
  readonly status: CommandStatus
  /** The params of the running or last call. */
  readonly params: P | undefined
  readonly result: R | undefined
  readonly error: ErrorView | undefined
  /** Validation messages by field path, from the server or the client's params check. */
  readonly fieldErrors: FieldErrors
  /** Validation messages that belong to no field. */
  readonly formErrors: readonly string[]
  readonly decision: PendingDecision | undefined
  readonly preview: PreviewState<R> | undefined
}

/** How a submit ended. */
export type CommandOutcome<R> =
  | { readonly status: "succeeded"; readonly result: R }
  | { readonly status: "previewed"; readonly outcome: R }
  | { readonly status: "failed"; readonly error: ErrorView }
  | { readonly status: "cancelled" }

/** Options of {@link createCommand}. */
export interface CommandOptions<P, R> {
  /** Sends the call. */
  readonly send: (params: P, options?: CallOptions) => Promise<R>
  /** Recognises a decision the method declares; without it a decision-required answer is a plain confirmation. */
  readonly decisionQuestion?: (error: unknown) => DecisionQuestionLike | undefined
  /** A previewable command (ADR-0104): `submit` previews and {@link Command.commit} applies the previewed outcome. */
  readonly preview?: boolean
  /** How many decisions one submit answers before it fails. Defaults to 10. */
  readonly maxDecisions?: number
  /** Called once a call succeeded and committed (never for a preview). */
  readonly onSuccess?: (result: R, params: P) => void | Promise<void>
  /** Called once a submit failed with an error a form does not show on its fields. */
  readonly onError?: (error: ErrorView, params: P) => void
}

/** A command's store. */
export interface Command<P, R> {
  getSnapshot(): CommandSnapshot<P, R>
  subscribe(listener: () => void): () => void
  /** Sends the command (or its preview); resolves once it succeeded, previewed, failed or was cancelled. */
  submit(params: P): Promise<CommandOutcome<R>>
  /** Answers the pending decision; the call is sent again with the answer. */
  answer(answer: DecisionAnswer): void
  /** Declines the pending decision; the submit ends as cancelled. */
  cancelDecision(): void
  /** Applies the previewed outcome: sends the params again with the outcome's fingerprint. */
  commit(): Promise<CommandOutcome<R>>
  /** Drops the preview without applying it. */
  discardPreview(): void
  /** Removes a field's server messages and those of what is below it, once the person changed the field. */
  clearFieldError(path: string): void
  /** Back to idle. */
  reset(): void
}

interface DecisionInput {
  readonly code: string
  readonly item?: string
  readonly option?: string
}

const IDLE: CommandSnapshot<never, never> = {
  status: "idle",
  params: undefined,
  result: undefined,
  error: undefined,
  fieldErrors: {},
  formErrors: [],
  decision: undefined,
  preview: undefined,
}

/** Creates a command's store. */
export function createCommand<P, R>(options: CommandOptions<P, R>): Command<P, R> {
  let snapshot: CommandSnapshot<P, R> = IDLE
  const listeners = new Set<() => void>()
  let pendingAnswer: ((answer: DecisionAnswer | typeof CANCEL) => void) | undefined
  let run = 0

  const set = (next: Partial<CommandSnapshot<P, R>>) => {
    snapshot = {...snapshot, ...next}
    for (const listener of [...listeners]) listener()
  }

  const ask = (question: PendingDecision) =>
    new Promise<DecisionAnswer | typeof CANCEL>((resolve) => {
      pendingAnswer = resolve
      set({status: "deciding", decision: question})
    })

  // Sends `params`, answering decisions until the call succeeds, fails otherwise, or the person declines.
  async function send(params: P, token: number): Promise<{ ok: true; result: R } | { ok: false; error: unknown } | { ok: "cancelled" }> {
    let decisions = readDecisions(params)
    const limit = options.maxDecisions ?? 10
    for (let asked = 0; ; asked++) {
      const request = (decisions === undefined ? params : {...params, decisions}) as P
      try {
        return {ok: true, result: await options.send(request)}
      } catch (error) {
        if (token !== run) return {ok: "cancelled"}
        const question = questionOf(error, options.decisionQuestion)
        if (question === undefined || asked >= limit) return {ok: false, error}
        const answer = await ask(question)
        if (token !== run) return {ok: "cancelled"}
        if (answer === CANCEL) return {ok: "cancelled"}
        decisions = addAnswer(decisions, question, answer)
        set({status: "pending", decision: undefined})
      }
    }
  }

  async function execute(params: P, request: P, previewing: boolean): Promise<CommandOutcome<R>> {
    const token = ++run
    set({...IDLE, status: "pending", params, preview: previewing ? undefined : snapshot.preview})
    const outcome = await send(request, token)
    if (token !== run) return {status: "cancelled"}
    if (outcome.ok === "cancelled") {
      set({status: "idle", decision: undefined})
      return {status: "cancelled"}
    }
    if (outcome.ok) {
      if (previewing) {
        set({status: "previewed", decision: undefined, preview: {outcome: outcome.result, changed: false}})
        return {status: "previewed", outcome: outcome.result}
      }
      set({status: "succeeded", result: outcome.result, decision: undefined, preview: undefined})
      await options.onSuccess?.(outcome.result, params)
      return {status: "succeeded", result: outcome.result}
    }
    if (!previewing && options.preview === true && isPreviewChanged(outcome.error)) {
      const changed = classifyError(outcome.error).data as R
      set({status: "previewed", decision: undefined, preview: {outcome: changed, changed: true}})
      return {status: "previewed", outcome: changed}
    }
    const error = classifyError(outcome.error)
    if (error.kind === "cancelled") {
      set({status: "idle", decision: undefined})
      return {status: "cancelled"}
    }
    set({
      status: "failed",
      error,
      fieldErrors: error.fieldErrors,
      formErrors: error.formErrors,
      decision: undefined,
      preview: undefined,
    })
    if (error.kind !== "validation") options.onError?.(error, params)
    return {status: "failed", error}
  }

  return {
    getSnapshot: () => snapshot,
    subscribe(listener) {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
    submit(params) {
      const previewing = options.preview === true
      const request = previewing ? ({...params, preview: true, previewFingerprint: null} as P) : params
      return execute(params, request, previewing)
    },
    async commit() {
      const preview = snapshot.preview
      const params = snapshot.params
      if (preview === undefined || params === undefined) return {status: "cancelled"}
      const fingerprint = (preview.outcome as { previewFingerprint?: unknown } | null)?.previewFingerprint ?? null
      return execute(params, {...params, preview: false, previewFingerprint: fingerprint} as P, false)
    },
    answer(answer) {
      const resolve = pendingAnswer
      pendingAnswer = undefined
      resolve?.(answer)
    },
    cancelDecision() {
      const resolve = pendingAnswer
      pendingAnswer = undefined
      resolve?.(CANCEL)
    },
    discardPreview() {
      if (snapshot.preview !== undefined) set({status: "idle", preview: undefined})
    },
    clearFieldError(path) {
      const messages = Object.entries(snapshot.fieldErrors)
      const rest = messages.filter(([at]) => at !== path && !isBelow(at, path))
      if (rest.length < messages.length) set({fieldErrors: Object.fromEntries(rest)})
    },
    reset() {
      run++
      const resolve = pendingAnswer
      pendingAnswer = undefined
      resolve?.(CANCEL)
      set(IDLE)
    },
  }
}

const CANCEL = Symbol("cancel")

/** Whether the path `at` names a member or an item of what is at `path`. */
export function isBelow(at: string, path: string): boolean {
  return at.startsWith(path) && (at[path.length] === "." || at[path.length] === "[")
}

function readDecisions(params: unknown): readonly DecisionInput[] | undefined {
  const decisions = (params as { decisions?: readonly DecisionInput[] | null } | null)?.decisions
  return decisions ?? undefined
}

function questionOf(
  error: unknown,
  declared: ((error: unknown) => DecisionQuestionLike | undefined) | undefined
): PendingDecision | undefined {
  const fromClient = declared?.(error)
  if (fromClient !== undefined) {
    return {code: fromClient.code, message: fromClient.message, options: fromClient.options, perItem: fromClient.perItem, data: fromClient.data}
  }
  const classified = classifyError(error)
  if (classified.kind !== "decision_required") return undefined
  // A decision the client does not declare: a confirmation without options.
  return {code: classified.code, message: classified.message, options: [], perItem: false, data: classified.data}
}

// The request's decisions with the answer added; a new answer replaces an earlier one for the same code and item
// (the generated answerDecision).
function addAnswer(
  decisions: readonly DecisionInput[] | undefined,
  question: PendingDecision,
  answer: DecisionAnswer
): DecisionInput[] {
  const added: DecisionInput[] =
    question.perItem && typeof answer === "object" && answer !== null
      ? Object.entries(answer).map(([item, option]) => ({code: question.code, item, option}))
      : [answer === undefined ? {code: question.code} : {code: question.code, option: String(answer)}]
  const replaced = (existing: DecisionInput) =>
    added.some((next) => next.code === existing.code && next.item === (existing.item ?? undefined))
  return [...(decisions ?? []).filter((existing) => !replaced(existing)), ...added]
}
