// The module's contribution kit and route guards, bound to its own vocabulary (ADR-0200, ADR-0214).
import {createContributionKit} from "@swimmesberger/elarion-contributions"
import {createRouteFactoryGuards} from "@swimmesberger/elarion-contributions/tanstack-router"
import type {ModuleVocabulary} from "./generated/vocabulary.js"

export const {defineModule, contribute} = createContributionKit<ModuleVocabulary>()
export const {redirectUnless} = createRouteFactoryGuards<ModuleVocabulary>()
