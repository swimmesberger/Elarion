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
export {matchedParts, type TextPart} from "./search-text.js"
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
export {classifyError, isErrorView, isPreviewChanged, unlessMissing, type ErrorKind, type ErrorView} from "./errors.js"
export {
  formatPath,
  getPath,
  issuesToFieldErrors,
  memberSchema,
  parsePath,
  requiredMembers,
  setPath,
  validateWithSchema,
  type FieldErrors,
  type ParsingSchema,
  type StandardIssue,
  type StandardResult,
  type StandardSchemaLike,
} from "./schema.js"
export {
  formatValue,
  valueFieldSchema,
  valueLimits,
  valueToSend,
  type LabelledSchema,
  type ValueChoice,
  type ValueField,
  type ValueFieldKind,
  type ValueFieldMember,
  type ValueShape,
} from "./value-field.js"
export {isId, isTraceId, traceTime, type TimeRange} from "./ids.js"
export {shorten} from "./text.js"
export {httpBaseUrl, type TransportUrls} from "./transport.js"
export {createLabels, defaultLabels, errorLabelKeys, type LabelOptions, type LabelParams, type Labels} from "./labels.js"
export {clientEventSource, decideCall, refusalText, type ClientEvents, type ClientEventSource} from "./gating.js"
export {
  decimalSeparator,
  durationKind,
  durationMinutes,
  durationValue,
  formatDuration,
  formatTimeSpan,
  fromTimeSpan,
  parseDuration,
  parseTimeSpan,
  timeSpanSeconds,
  toTimeSpan,
  type DurationKind,
  type DurationParseOptions,
} from "./duration.js"
export {
  addDays,
  addMonths,
  calendarMonth,
  instantToWallTime,
  isIsoDate,
  isoDate,
  localDateOrder,
  monthTitle,
  parseLocalDate,
  todayIso,
  wallTimeToInstant,
  weekdayNames,
  weekdayOf,
  weekStart,
  type CalendarDay,
  type DatePart,
} from "./dates.js"
