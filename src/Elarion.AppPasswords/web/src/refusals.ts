// What the page says for a refused call.
import {classifyError} from "@swimmesberger/elarion-ui-headless"

const CODES: Readonly<Record<string, string>> = {
  "service_account.not_found": "serviceAccounts.error.notFound",
  "service_account.name_taken": "serviceAccounts.error.nameTaken",
  "service_account.changed": "serviceAccounts.error.changed",
  "service_account.unknown_permission": "serviceAccounts.error.unknownPermission",
  "service_account.own_store_required": "serviceAccounts.error.ownStoreRequired",
}

/** The label for a refusal; the rights that are missing stand in the server's own message, which has their names. */
export function messageOf(error: unknown): string | undefined {
  const {code, message} = classifyError(error)
  return code === "service_account.right_not_held" ? message : CODES[code]
}

export function wasChanged(error: unknown): boolean {
  return classifyError(error).code === "service_account.changed"
}
