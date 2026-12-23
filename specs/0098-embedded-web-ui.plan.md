---
type: Plan
title: "Plan 0098: a web UI inside the application's executable"
description: "Which projects carry the embedded web UI, how the pack is built and read, and which test covers each requirement of spec 0098."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T16:30:00Z }
status: draft
---
# Plan 0098: a web UI inside the application's executable

The plan for [spec 0098](0098-embedded-web-ui.md). The design and the rejected alternatives are in
[ADR-0259](../docs/decisions/0259-the-web-ui-is-one-resource-inside-the-application.md), the measurements in the
[research note](../docs/research/2026-12-23-serving-a-web-ui-from-a-native-aot-executable.md).

## What changes

- `src/Shared/WebUi`: the format of the pack (an index, then the contents) and the rules for its files (what is left
  out, content types, entity tags). The package and the build tool compile the same source, so they cannot disagree.
- `Elarion.AspNetCore.WebUi.Tool` (new, not a package of its own): writes the pack from a folder.
- `Elarion.AspNetCore.WebUi` (new package): `MapElarionWebUi`, `ElarionWebUiOptions`, the endpoint, and
  `buildTransitive/Elarion.AspNetCore.WebUi.targets`, which runs the tool the package carries and embeds its output.
- `Elarion.AspNetCore`: its internals are visible to the new package, which answers through `FileRequestDecision` as
  the streamed file response does.
- `samples/Notebook`: a web application, embedded into the host, and `web-ui-smoke.sh`, which CI runs against the
  executable in an empty folder.

## Tests

`WebUiEndToEndTests` runs over a real Kestrel host with a pack written by the build tool. `WebUiBuildTests` builds,
runs and publishes a host with the SDK. `web-ui-smoke.sh` runs the Native AOT executable.

| Requirement | Tests |
|---|---|
| FR-001 | `ABuiltWebUi_IsInTheAssembly_AndIsPackedAgainOnlyWhenItChanged`, `web-ui-smoke.sh` |
| FR-002 | `WhatIsNotThere_Is404` (`/.vite/manifest.json`, `/.DS_Store`), `OtherFiles_AreServedWhereTheyLie` |
| FR-003 | `web-ui-smoke.sh` |
| FR-004 | `ACompressedScript_IsSentInTheFormTheClientPrefers`, `AnImage_IsSentAsItIs_AndDependsOnNoHeader` |
| FR-005 | the handler holds no compression code; `ServingALargeFile_AllocatesNoCopyOfIt` |
| FR-006 | `ACompressedScript_IsSentInTheFormTheClientPrefers` |
| FR-007 | `ACompressedScript_IsSentInTheFormTheClientPrefers`, `AnImage_IsSentAsItIs_AndDependsOnNoHeader`, `EveryForm_HasAStrongTagOfItsOwn_AndOnlyItsOwnAnswers304`, `ARange_IsAnsweredWithThatPart` |
| FR-008 | `EveryForm_HasAStrongTagOfItsOwn_AndOnlyItsOwnAnswers304`, `TheSameFiles_GiveTheSamePack` |
| FR-009 | `AHead_AnswersTheHeadersOfTheGet_WithoutContent`, `ARange_IsAnsweredWithThatPart`, `ARangePastTheEnd_AndAFailedPrecondition_SendNoFile` |
| FR-010 | `ContentHashedFiles_AreKept_AndTheOthersAreAskedForAgain` |
| FR-011 | `TheApplication_ReplacesTheCachingOfAPath_AndNamesItsAssetFolder` |
| FR-012 | `ACompressedScript_IsSentInTheFormTheClientPrefers`, `AnImage_IsSentAsItIs_AndDependsOnNoHeader` |
| FR-013 | `ARouteAPersonOpens_GetsTheStartPage` |
| FR-014, FR-015 | `WhatIsNotThere_Is404` |
| FR-016 | `AnEndpointOfTheApplication_WinsOverTheWebUi_WhereverItIsMapped` |
| FR-017 | `BelowThePrefixOfAGroup_OnlyThatPrefixIsTheWebUis`, `BelowAPathBase_EveryPathWorks` |
| FR-018 | `TheConventions_SayWhoMayLoadTheWebUi` |
| FR-019 | `WithoutAWebUi_TheBrowserSaysWhatToDo_AndTheLogWarns`, `WithoutABuiltWebUi_TheBuildGoesOn_TheHostSaysSo_AndAPublishFails` |
| FR-020 | `WithoutABuiltWebUi_TheBuildGoesOn_TheHostSaysSo_AndAPublishFails` |
| FR-021 | `AFolder_IsReadAnewForEachRequest_WithTheSameRules` |
| FR-022 | `ABuiltWebUi_IsInTheAssembly_AndIsPackedAgainOnlyWhenItChanged` |
| FR-023 | `APackagedModulesUi_ReachesTheHostInTheWebApplicationsOutput_WhenItIsCopiedFirst`, and the `Module template` job in CI with a real module package and Vite |
| FR-024 | the Notebook host's Native AOT publish in CI, which treats warnings as errors |

SC-001 is `web-ui-smoke.sh`; SC-002 and SC-003 are measured in the research note, SC-003 also by
`ServingALargeFile_AllocatesNoCopyOfIt`.
