// @swimmesberger/elarion-ui-headless/react: the hooks over the headless state on TanStack Query, and the shell
// contract (ADR-0112).
export {useList, useListFilter, type ListHandle, type UseListOptions} from "./list.js"
export {useListSearch, type ListSearchHandle, type UseListSearchOptions} from "./search.js"
export {
  useCommand,
  useCommandForm,
  type CommandFormHandle,
  type CommandHandle,
  type FieldBinding,
  type UseCommandFormOptions,
  type UseCommandOptions,
} from "./command.js"
export {
  useChangeMany,
  type ChangedMany,
  type ChangeManyHandle,
  type ChangeManyMethod,
  type UseChangeManyOptions,
} from "./change-many.js"
export {FOLLOW_DELAY_MS, useFollow, type FollowOptions} from "./follow.js"
export {useCanCall} from "./gating.js"
export {useNow} from "./now.js"
export {
  RecordLink,
  RelatedLinks,
  shellRecordPages,
  shellRelatedLinks,
  useRelatedLinks,
  type RecordLinkProps,
  type RecordPage,
  type RelatedFact,
  type RelatedLink,
  type RelatedLinksProps,
  type RelatedRecord,
} from "./records.js"
export {
  searchTarget,
  useShellSearch,
  type SearchGroup,
  type ShellSearch,
  type UseShellSearchOptions,
} from "./shell-search.js"
export {
  createShell,
  navigationTree,
  operationsSection,
  phoneTabs,
  ShellErrorBoundary,
  ShellLink,
  ShellProvider,
  shellDashboardWidgets,
  shellNavigation,
  shellNavigationSections,
  shellQuickActions,
  shellSearchProviders,
  shellSettingsSections,
  useLabels,
  useOptionalShell,
  useShell,
  type ConfirmRequest,
  type DashboardWidget,
  type NavigationGroup,
  type NavigationItem,
  type NavigationSection,
  type QuickAction,
  type SearchContext,
  type SearchProvider,
  type SearchResult,
  type SettingsSection,
  type Shell,
  type ShellCapabilities,
  type ShellErrorBoundaryProps,
  type ShellIcon,
  type ShellInit,
  type ShellLinkProps,
  type ShellNavigateOptions,
  type ShellNavigation,
  type ShellNavigationTarget,
  type ShellNotification,
  type ShellTransport,
} from "./shell.js"
