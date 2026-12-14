// The module's contribution kit and route guards, bound to its own vocabulary merged with the vocabulary of the
// module it gates on (ADR-0214): the book-time row action names TimeTracking's module and permission.
import {createContributionKit, type MergeVocabularies} from "@swimmesberger/elarion-contributions"
import {createRouteFactoryGuards} from "@swimmesberger/elarion-contributions/tanstack-router"
import type {ModuleVocabulary as TimeTrackingVocabulary} from "@acme/time-tracking"
import type {ModuleVocabulary} from "./generated/vocabulary.js"

export type ClientsVocabulary = MergeVocabularies<[ModuleVocabulary, TimeTrackingVocabulary]>

export const {defineModule, defineExtensionPoint, contribute} = createContributionKit<ClientsVocabulary>()
export const {redirectUnless} = createRouteFactoryGuards<ModuleVocabulary>()
