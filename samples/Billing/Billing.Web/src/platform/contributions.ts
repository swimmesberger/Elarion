// The application's capability vocabulary, the generated literal unions of the whole host: the router context and the
// shell read capabilities through it. Each module's UI package binds its contribution kit to its own vocabulary
// instead (ADR-0200, ADR-0214).
import type {FlagName, ModuleName, PermissionName, RoleName} from "@/generated/session-client"

export interface AppVocabulary {
  module: ModuleName
  permission: PermissionName
  flag: FlagName
  role: RoleName
}
