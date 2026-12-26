// Confirmation, decision and preview dialogs. A confirmation asks before something happens (the shell's
// `confirm`); a decision dialog answers what the server asked (ADR-0101); a preview dialog shows what a
// previewable command would do and applies it (ADR-0104).
import {useCallback, useEffect, useId, useRef, useState, type FormEvent, type ReactNode, type RefObject} from "react"
import {LoaderCircleIcon} from "lucide-react"
import type {CommandHandle, ConfirmRequest} from "@swimmesberger/elarion-ui-headless/react"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import type {ErrorView, PendingDecision} from "@swimmesberger/elarion-ui-headless"
import {cn} from "../lib/cn.js"
import {Button} from "../primitives/button.js"
import {Input} from "../primitives/form-controls.js"
import {
  AlertDialog,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "../primitives/overlays.js"
import {SegmentedControl} from "../primitives/segmented-control.js"
import {Field} from "./field.js"
import {ErrorState, errorViewOf, isErrorView} from "./states.js"

/** What a confirmation asks: the shell's request, and what only Elarion's dialog can show. */
export interface ConfirmDialogRequest extends Omit<ConfirmRequest, "description"> {
  /** What will happen: a label key, a text, or a node of any size without controls. */
  readonly description?: ReactNode
  /** Between the description and the buttons: controls that change what the action does, or what has to be known. */
  readonly content?: ReactNode
  /** A text the person has to type, such as the name of what is deleted, before the confirm button works. */
  readonly requiredText?: string
}

/** The props of {@link ConfirmDialog}. */
export interface ConfirmDialogProps {
  readonly open: boolean
  /** Called with false when the person cancels and when the action succeeded. */
  readonly onOpenChange: (open: boolean) => void
  readonly request: ConfirmDialogRequest
  /**
   * The action. When it returns a promise (a command's `submit`, a mutation's `mutateAsync`), the dialog stays open
   * and blocked until it settles: it closes on success, and shows the error of a rejection or of a command's failed
   * outcome. Any other return value closes the dialog at once.
   */
  readonly onConfirm: () => unknown
  /** Holds the confirm button back while `request.content` is not filled in. */
  readonly confirmDisabled?: boolean
}

/** A confirmation: the question, and the action that runs on confirm. */
export function ConfirmDialog({onOpenChange, ...props}: ConfirmDialogProps) {
  const running = useRef(false)
  return <Confirmation {...props} running={running} onClose={() => onOpenChange(false)}/>
}

interface ConfirmationProps extends Omit<ConfirmDialogProps, "onOpenChange"> {
  /** Whether the action runs, which blocks the dialog. */
  readonly running: RefObject<boolean>
  readonly onClose: (confirmed: boolean) => void
}

function Confirmation({open, onClose, running, ...props}: ConfirmationProps) {
  // Radix returns the focus to a dialog's trigger only, and this dialog has none.
  const opener = useRef<Element | null>(null)
  return (
    <AlertDialog open={open} onOpenChange={(next) => {
      if (!next && !running.current) onClose(false)
    }}>
      <AlertDialogContent
        className="max-h-[calc(100dvh-2rem)] overflow-y-auto"
        onOpenAutoFocus={() => {
          opener.current = document.activeElement
        }}
        onCloseAutoFocus={(event) => {
          if (!(opener.current instanceof HTMLElement) || !opener.current.isConnected) return
          event.preventDefault()
          opener.current.focus()
        }}
      >
        <ConfirmationForm {...props} running={running} onClose={onClose}/>
      </AlertDialogContent>
    </AlertDialog>
  )
}

// The dialog's content, mounted while it is open, so that what was typed and what failed are gone the next time.
function ConfirmationForm({request, onConfirm, confirmDisabled = false, running, onClose}: Omit<ConfirmationProps, "open">) {
  const labels = useLabels()
  const [typed, setTyped] = useState("")
  const [pending, setPending] = useState(false)
  const [error, setError] = useState<ErrorView | undefined>(undefined)
  const mounted = useRef(false)
  useEffect(() => {
    mounted.current = true
    return () => {
      mounted.current = false
      running.current = false
    }
  }, [running])
  const {description, requiredText} = request
  const blocked = confirmDisabled || (requiredText !== undefined && typed !== requiredText)

  function settle(failure: Failure | undefined) {
    // The page closed the dialog in the meantime; it may already ask something else.
    if (!mounted.current) return
    running.current = false
    setPending(false)
    if (failure === undefined) onClose(true)
    else setError(failure.error)
  }

  function submit(event: FormEvent) {
    event.preventDefault()
    // React hands a portal's events to the tree around it too: a form there must not take this one for its own.
    event.stopPropagation()
    if (blocked || running.current) return
    setError(undefined)
    const result = onConfirm()
    if (!isPromise(result)) {
      onClose(true)
      return
    }
    running.current = true
    setPending(true)
    result.then((value) => settle(failureOf(value)), (reason: unknown) => settle(failureOfRejection(reason)))
  }

  return (
    <form className="contents" onSubmit={submit}>
      <AlertDialogHeader>
        <AlertDialogTitle className="wrap-anywhere">{labels.t(request.title ?? "elarion.confirm.title")}</AlertDialogTitle>
        {description === undefined || typeof description === "string" ? (
          <AlertDialogDescription className="wrap-anywhere">
            {description !== undefined
              ? labels.t(description)
              : request.destructive ? labels.t("elarion.confirm.destructive") : ""}
          </AlertDialogDescription>
        ) : (
          <AlertDialogDescription asChild>
            <div className="flex flex-col gap-2 wrap-anywhere">{description}</div>
          </AlertDialogDescription>
        )}
      </AlertDialogHeader>
      {request.content}
      {requiredText !== undefined && (
        <Field label={labels.t("elarion.confirm.type", {text: requiredText})}>
          {(control) => (
            <Input
              {...control}
              value={typed}
              onChange={(event) => setTyped(event.target.value)}
              readOnly={pending}
              autoComplete="off"
              autoCapitalize="off"
              spellCheck={false}
              className="font-mono"
            />
          )}
        </Field>
      )}
      {error !== undefined && <ErrorState error={error} className="p-4"/>}
      <AlertDialogFooter>
        <AlertDialogCancel disabled={pending}>{labels.t(request.cancelLabel ?? "elarion.action.cancel")}</AlertDialogCancel>
        {/* Not `disabled` while the action runs: the button would lose the focus, and with it the place to try again. */}
        <Button
          type="submit"
          variant={request.destructive ? "destructive" : "default"}
          disabled={blocked}
          aria-disabled={pending || undefined}
          className="aria-disabled:pointer-events-none aria-disabled:opacity-50"
        >
          {pending && <LoaderCircleIcon className="animate-spin motion-reduce:animate-none" aria-hidden/>}
          {labels.t(request.confirmLabel ?? "elarion.action.confirm")}
        </Button>
      </AlertDialogFooter>
      <span role="status" className="sr-only">{pending ? labels.t("elarion.confirm.pending") : ""}</span>
    </form>
  )
}

function isPromise(value: unknown): value is PromiseLike<unknown> {
  return typeof value === "object" && value !== null && "then" in value && typeof value.then === "function"
}

/** Why the action did not happen; without an error when the person cancelled it, in a decision dialog for example. */
interface Failure {
  readonly error: ErrorView | undefined
}

function failureOfRejection(reason: unknown): Failure {
  const error = errorViewOf(reason)
  return {error: error.kind === "cancelled" ? undefined : error}
}

// A command's `submit` resolves when it failed too (CommandOutcome). Its cancelled outcome is the status alone, which
// tells it from a result that has a status of its own.
function failureOf(value: unknown): Failure | undefined {
  if (typeof value !== "object" || value === null || !("status" in value)) return undefined
  if (value.status === "failed" && "error" in value && isErrorView(value.error)) return {error: value.error}
  if (value.status === "cancelled" && Object.keys(value).length === 1) return {error: undefined}
  return undefined
}

interface Question {
  readonly id: number
  readonly open: boolean
  readonly request: ConfirmDialogRequest
  readonly action?: (() => unknown) | undefined
}

/**
 * Asks with Elarion's dialog: render `dialog` once and call `confirm`.
 *
 * `confirm(request)` resolves with the person's answer, so it is the shell's `confirm`: render the dialog in the shell
 * and pass it to the ShellProvider. `confirm(request, action)` runs the action before the dialog closes, as
 * {@link ConfirmDialog} does, and resolves true once it succeeded and false when the person cancelled, also after a
 * failure. A question that is open is declined by the next one; while an action runs, the next one is declined.
 */
export function useConfirmDialog(): {
  readonly confirm: (request: ConfirmDialogRequest, action?: () => unknown) => Promise<boolean>
  readonly dialog: ReactNode
} {
  const [question, setQuestion] = useState<Question>({id: 0, open: false, request: {}})
  const running = useRef(false)
  const resolver = useRef<((confirmed: boolean) => void) | undefined>(undefined)
  const settle = useCallback((confirmed: boolean) => {
    resolver.current?.(confirmed)
    resolver.current = undefined
    setQuestion((current) => ({...current, open: false}))
  }, [])
  const confirm = useCallback((request: ConfirmDialogRequest, action?: () => unknown) => {
    if (running.current) return Promise.resolve(false)
    resolver.current?.(false)
    setQuestion((current) => ({id: current.id + 1, open: true, request, action}))
    return new Promise<boolean>((resolve) => {
      resolver.current = resolve
    })
  }, [])
  const dialog = (
    <Confirmation
      // A question that replaces an open one starts afresh.
      key={question.id}
      open={question.open}
      request={question.request}
      onConfirm={() => question.action?.()}
      running={running}
      onClose={settle}
    />
  )
  return {confirm, dialog}
}

/** One item a per-item decision asks about. */
export interface DecisionItem {
  readonly key: string
  readonly label: ReactNode
}

/**
 * The decision a command's call is waiting for: the server's question with its declared options; for a per-item
 * decision, an option per item (`items` reads them from the question's data). Labels: the title is
 * `{method}.decision.{code}.title` when defined, an option `{method}.decision.{code}.{option}`.
 */
export function DecisionDialog<P, R>({command, items}: {
  readonly command: CommandHandle<P, R>
  readonly items?: (decision: PendingDecision) => readonly DecisionItem[]
}) {
  const labels = useLabels()
  const decision = command.decision
  const prefix = decision === undefined ? "" : `${command.method}.decision.${decision.code}`
  const optionText = (option: string) => {
    const key = `${prefix}.${option}`
    return labels.has(key) ? labels.t(key) : option
  }
  const titleKey = `${prefix}.title`
  return (
    <Dialog open={decision !== undefined} onOpenChange={(open) => {
      if (!open) command.cancelDecision()
    }}>
      {decision !== undefined && (
        <DialogContent>
          <DialogHeader>
            <DialogTitle>{labels.has(titleKey) ? labels.t(titleKey) : labels.t("elarion.decision.title")}</DialogTitle>
            <DialogDescription>{decision.message}</DialogDescription>
          </DialogHeader>
          {decision.perItem && items !== undefined ? (
            <PerItemDecision decision={decision} items={items(decision)} optionText={optionText} onAnswer={command.answer} onCancel={command.cancelDecision}/>
          ) : (
            <DialogFooter>
              <Button variant="outline" onClick={command.cancelDecision}>{labels.t("elarion.action.cancel")}</Button>
              {decision.options.length === 0 ? (
                <Button onClick={() => command.answer(undefined)}>{labels.t("elarion.action.confirm")}</Button>
              ) : (
                decision.options.map((option) => (
                  <Button key={option} variant={option === decision.options[0] ? "default" : "secondary"} onClick={() => command.answer(option)}>
                    {optionText(option)}
                  </Button>
                ))
              )}
            </DialogFooter>
          )}
        </DialogContent>
      )}
    </Dialog>
  )
}

function PerItemDecision({decision, items, optionText, onAnswer, onCancel}: {
  readonly decision: PendingDecision
  readonly items: readonly DecisionItem[]
  readonly optionText: (option: string) => string
  readonly onAnswer: (answer: Readonly<Record<string, string>>) => void
  readonly onCancel: () => void
}) {
  const labels = useLabels()
  const id = useId()
  const first = decision.options[0] ?? "confirm"
  const [answers, setAnswers] = useState<Readonly<Record<string, string>>>(() => Object.fromEntries(items.map((item) => [item.key, first])))
  return (
    <>
      <ul className="flex max-h-80 flex-col gap-2 overflow-y-auto">
        {items.map((item, index) => (
          <li key={item.key} className="flex flex-wrap items-center justify-between gap-2 rounded-md border p-2">
            <span id={`${id}-${index}`} className="min-w-0 text-sm wrap-anywhere">{item.label}</span>
            <SegmentedControl
              aria-labelledby={`${id}-${index}`}
              options={decision.options.map((option) => ({value: option, label: optionText(option)}))}
              value={answers[item.key]}
              onValueChange={(option) => setAnswers({...answers, [item.key]: option})}
            />
          </li>
        ))}
      </ul>
      <DialogFooter>
        <Button variant="outline" onClick={onCancel}>{labels.t("elarion.action.cancel")}</Button>
        <Button onClick={() => onAnswer(answers)}>{labels.t("elarion.action.confirm")}</Button>
      </DialogFooter>
    </>
  )
}

/**
 * The preview of a previewable command: what it would do, rendered by `children`, applied by "Apply". When the
 * commit was refused because the outcome changed, the dialog shows the new outcome and says so.
 */
export function PreviewDialog<P, R>({command, title, children, className}: {
  readonly command: CommandHandle<P, R>
  /** A label key or text; Elarion's "Check before applying" when omitted. */
  readonly title?: string
  readonly children: (outcome: R) => ReactNode
  readonly className?: string
}) {
  const labels = useLabels()
  const preview = command.preview
  const open = preview !== undefined && (command.status === "previewed" || command.status === "pending")
  return (
    <Dialog open={open} onOpenChange={(next) => {
      if (!next) command.discardPreview()
    }}>
      {preview !== undefined && (
        <DialogContent className={cn("sm:max-w-2xl", className)}>
          <DialogHeader>
            <DialogTitle>{labels.t(title ?? "elarion.preview.title")}</DialogTitle>
            {preview.changed && (
              <DialogDescription role="status" className="text-destructive">{labels.t("elarion.preview.changed")}</DialogDescription>
            )}
          </DialogHeader>
          <div className="max-h-[60vh] overflow-y-auto">{children(preview.outcome)}</div>
          <DialogFooter>
            <Button variant="outline" onClick={command.discardPreview}>{labels.t("elarion.action.cancel")}</Button>
            <Button onClick={() => void command.commit()} disabled={command.isPending}>
              {command.isPending ? labels.t("elarion.action.submitting") : labels.t("elarion.action.commit")}
            </Button>
          </DialogFooter>
        </DialogContent>
      )}
    </Dialog>
  )
}
