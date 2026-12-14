---
type: Specification
title: "Spec 0061: a rule that cannot be inverted is reported when the application builds"
description: "A rule passed to WhereAuthorizedFor or WhereAuthorizedForAll that contains QueryAuthorizers.From, QueryAuthorizers.When or an authorizer without an inverse is reported as ELAUTH011 when the application builds, instead of only throwing the first time the inverse is asked."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-14T12:00:00Z }
status: draft
---
# Spec 0061: a rule that cannot be inverted is reported when the application builds

## Intent

The published page [resource authorization](../docs/concepts/resource-authorization.mdx#who-may-see-a-record) is the
baseline: `WhereAuthorizedFor` and `WhereAuthorizedForAll` read a resource rule as a relation between a row and a
principal, and a rule with a part that has no relation (`QueryAuthorizers.From`, `QueryAuthorizers.When`, an authorizer
that does not implement `IPrincipalQueryAuthorizer<T>`) throws `NotSupportedException` the first time the inverse is
asked ([ADR-0095](../docs/decisions/0095-one-resource-rule-for-list-point-check-and-complement.md)). An application
that composes its rules in one place and asks the inverse in another finds out at run time, in a test that happens to
reach the call, or in production. After this change the build says so: the call is reported as `ELAUTH011`, naming the
part, wherever in the application the rule was composed. The rule types and the run-time refusal do not change.

## User scenarios

### A rule with an opaque part is reported at the inverse (P1)

- Given a rule in a `static readonly` field that composes `QueryAuthorizers.From` with `AnyOf`, when it is passed to
  `WhereAuthorizedFor`, then the build reports `ELAUTH011` as a warning on the argument, names `QueryAuthorizers.From`
  and the method, and points at the `From` call as an additional location.
- Given a rule built by helper methods of the application, one of which returns `QueryAuthorizers.When` and is passed
  as an argument to another, when the rule is passed to `WhereAuthorizedFor`, then `ELAUTH011` names
  `QueryAuthorizers.When`.
- Given a rule that contains an object of an authorizer type that does not implement `IPrincipalQueryAuthorizer<T>`,
  when it is passed to `WhereAuthorizedForAll`, then `ELAUTH011` names that type.
- Given a local assigned once with a rule that contains `From`, when it is passed to `WhereAuthorizedFor`, then
  `ELAUTH011` is reported.

### An invertible or unknown rule is not reported (P1)

- Given a rule composed only of `Rows`, `Unrestricted`, `ForUser`, `RequireUserId`, `WhenPermission`, `WhenRole`,
  `UnlessClaim`, `Via`, `AnyOf` and `AllOf`, when it is passed to either method, then nothing is reported.
- Given `From` inside `ForOperations`, then nothing is reported: whether the inverse consults it depends on the
  operation asked.
- Given a rule the build cannot follow (a parameter, an injected service, a field that is not `readonly`, a local
  assigned more than once), then nothing is reported.

## Requirements

- **FR-001**: A call of `WhereAuthorizedFor` or `WhereAuthorizedForAll` whose rule, followed through the
  application's source, contains `QueryAuthorizers.From`, `QueryAuthorizers.When` or an object of an authorizer type
  that does not implement `IPrincipalQueryAuthorizer<T>` MUST be reported as `ELAUTH011`.
- **FR-002**: `ELAUTH011` MUST follow the rule through the building blocks' arguments, `readonly` fields and get-only
  properties with an initializer, expression-bodied properties, locals assigned once, and methods of the same
  compilation that return an authorizer, with their parameters bound to the arguments of the call.
- **FR-003**: `ELAUTH011` MUST NOT be reported for a rule, or a part of one, that it cannot follow, nor for a part
  under `ForOperations`.
- **FR-004**: `ELAUTH011` MUST have severity Warning and MUST name the part and the method that would throw.
- **FR-005**: The run-time refusal (`NotSupportedException`) and the public API of the rules MUST NOT change.

## Success criteria

- **SC-001**: A rule that would make the inverse throw, composed the way the published page shows, fails a build that
  treats warnings as errors.
- **SC-002**: No invertible rule is reported.

## Out of scope

- A distinct type for invertible rules, so the compiler refuses a non-invertible one: it changes the return type of
  every building block and the parameter type of both methods, a breaking change for a check an analyzer gives
  without one.
- Following a rule into another assembly or through the service container.
- Reporting at the composition, where the rule may never be inverted.

## Decisions

- [ADR-0095](../docs/decisions/0095-one-resource-rule-for-list-point-check-and-complement.md): one resource rule for
  the list, the point check and the complement; an inverse is complete or refused.
