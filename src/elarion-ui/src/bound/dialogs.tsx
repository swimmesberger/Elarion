// Confirmation, decision and preview dialogs. A confirmation asks before something happens (the shell's
// `confirm`); a decision dialog answers what the server asked (ADR-0101); a preview dialog shows what a
// previewable command would do and applies it (ADR-0104).
import {useCallback, useRef, useState, type ReactNode} from "react"
import type {CommandHandle, ConfirmRequest} from "@swimmesberger/elarion-ui-headless/react"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import type {PendingDecision} from "@swimmesberger/elarion-ui-headless"
import {cn} from "../lib/cn.js"
import {Button} from "../primitives/button.js"
import {
  AlertDialog,
  AlertDialogAction,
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

/** A confirmation: the question, and what happens on confirm. */
export function ConfirmDialog({open, onOpenChange, request, onConfirm}: {
  readonly open: boolean
  readonly onOpenChange: (open: boolean) => void
  readonly request: ConfirmRequest
  readonly onConfirm: () => void
}) {
  const labels = useLabels()
  return (
    <AlertDialog open={open} onOpenChange={onOpenChange}>
      <AlertDialogContent>
        <AlertDialogHeader>
          <AlertDialogTitle>{labels.t(request.title ?? "elarion.confirm.title")}</AlertDialogTitle>
          <AlertDialogDescription>
            {request.description !== undefined
              ? labels.t(request.description)
              : request.destructive ? labels.t("elarion.confirm.destructive") : ""}
          </AlertDialogDescription>
        </AlertDialogHeader>
        <AlertDialogFooter>
          <AlertDialogCancel>{labels.t(request.cancelLabel ?? "elarion.action.cancel")}</AlertDialogCancel>
          <AlertDialogAction
            className={request.destructive ? "bg-destructive text-white hover:bg-destructive/90" : undefined}
            onClick={onConfirm}
          >
            {labels.t(request.confirmLabel ?? "elarion.action.confirm")}
          </AlertDialogAction>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  )
}

/**
 * The shell's `confirm` on Elarion's dialog: render `dialog` once in the shell and pass `confirm` to the
 * ShellProvider.
 */
export function useConfirmDialog(): { readonly confirm: (request: ConfirmRequest) => Promise<boolean>; readonly dialog: ReactNode } {
  const [request, setRequest] = useState<ConfirmRequest | undefined>(undefined)
  const resolver = useRef<((confirmed: boolean) => void) | undefined>(undefined)
  const settle = useCallback((confirmed: boolean) => {
    resolver.current?.(confirmed)
    resolver.current = undefined
    setRequest(undefined)
  }, [])
  const confirm = useCallback((next: ConfirmRequest) => {
    // A question still open is declined by the next one.
    resolver.current?.(false)
    setRequest(next)
    return new Promise<boolean>((resolve) => {
      resolver.current = resolve
    })
  }, [])
  const dialog = (
    <ConfirmDialog
      open={request !== undefined}
      request={request ?? {}}
      onOpenChange={(open) => {
        if (!open) settle(false)
      }}
      onConfirm={() => settle(true)}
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
  const first = decision.options[0] ?? "confirm"
  const [answers, setAnswers] = useState<Readonly<Record<string, string>>>(() => Object.fromEntries(items.map((item) => [item.key, first])))
  return (
    <>
      <ul className="flex max-h-80 flex-col gap-2 overflow-y-auto">
        {items.map((item) => (
          <li key={item.key} className="flex flex-wrap items-center justify-between gap-2 rounded-md border p-2">
            <span className="text-sm">{item.label}</span>
            <div role="group" className="flex gap-1">
              {decision.options.map((option) => (
                <Button
                  key={option}
                  size="sm"
                  variant={answers[item.key] === option ? "secondary" : "ghost"}
                  aria-pressed={answers[item.key] === option}
                  onClick={() => setAnswers({...answers, [item.key]: option})}
                >
                  {optionText(option)}
                </Button>
              ))}
            </div>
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
