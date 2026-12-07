// @swimmesberger/elarion-ui-headless: the state of Elarion's contracts without markup (ADR-0112). This entry is
// framework-free; the React hooks and the shell contract are in `/react`.
export {
  defineElarionClient,
  paramsSchemaOf,
  type CallOptions,
  type DecisionQuestionLike,
  type ElarionClient,
  type MethodInfoLike,
  type MethodMap,
  type MethodName,
  type MethodShape,
  type ParamsOf,
  type ResultOf,
  type SortKeyInfo,
} from "./client.js"
export {
  applyPreset,
  createListConfig,
  formatSort,
  goToPage,
  initialListState,
  listParams,
  nextPage,
  pageSizeOptions,
  previousPage,
  readPage,
  setFilter,
  setPageSize,
  sortDirectionOf,
  sortKeyInfo,
  toggleSort,
  type ListConfig,
  type ListConfigOptions,
  type ListState,
  type PageView,
  type PagingMode,
  type SortTerm,
} from "./list.js"
export {
  createCommand,
  type Command,
  type CommandOptions,
  type CommandOutcome,
  type CommandSnapshot,
  type CommandStatus,
  type DecisionAnswer,
  type PendingDecision,
  type PreviewState,
} from "./command.js"
export {createForm, visibleClientError, type Form, type FormOptions, type FormSnapshot} from "./form.js"
export {classifyError, isPreviewChanged, type ErrorKind, type ErrorView} from "./errors.js"
export {
  formatPath,
  getPath,
  issuesToFieldErrors,
  parsePath,
  requiredMembers,
  setPath,
  validateWithSchema,
  type FieldErrors,
  type StandardIssue,
  type StandardResult,
  type StandardSchemaLike,
} from "./schema.js"
export {createLabels, defaultLabels, errorLabelKeys, type LabelOptions, type LabelParams, type Labels} from "./labels.js"
export {decideCall, type ClientEventSource} from "./gating.js"
