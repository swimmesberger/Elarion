import { createContributionKit } from "@swimmesberger/elarion-contributions"

// The module's vocabulary, written by hand until the module's own client is generated from its operations: its name
// and the permissions its operations require (named like the operations).
export type ModuleName = "TemplateModule"
export type PermissionName = "templateModule.addItem" | "templateModule.listItems"

const { defineModule } = createContributionKit<{ module: ModuleName; permission: PermissionName }>()

// The module's manifest: switched off with the backend module, and contributing nothing yet. Add contributions to the
// shell's extension points here (navigation, pages), each behind the permission its page needs.
export const manifest = defineModule({
  name: "TemplateModule",
  when: { module: "TemplateModule" },
  contributes: [],
})
