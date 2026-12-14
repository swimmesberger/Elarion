// The contribution kit and the route guard of the package, bound to the module's vocabulary: a `when` clause naming a
// module, permission, flag or role the module does not have does not compile.
//
// A module that gates on a module it depends on binds the vocabularies merged instead, the other module's imported from
// that module's UI package:
//   createContributionKit<MergeVocabularies<[ModuleVocabulary, OtherVocabulary]>>()
// with MergeVocabularies from @swimmesberger/elarion-contributions, and the same type for createRouteFactoryGuards.
import {createContributionKit} from "@swimmesberger/elarion-contributions"
import {createRouteFactoryGuards} from "@swimmesberger/elarion-contributions/tanstack-router"
import type {ModuleVocabulary} from "./generated/vocabulary.js"

export const {defineModule, defineExtensionPoint, contribute} = createContributionKit<ModuleVocabulary>()

export const {redirectUnless} = createRouteFactoryGuards<ModuleVocabulary>()
