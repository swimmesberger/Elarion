---
type: Architecture Decision Record
title: "ADR-0128: Decimal bounds and scale are declared from decimals"
description: "Elarion ships two DataAnnotations attributes for decimals: [DecimalRange], a RangeAttribute reading its bounds from named decimal members, and [MaxDecimalPlaces], exported as multipleOf."
status: stable
---
# ADR-0128: Decimal bounds and scale are declared from decimals

- Status: Accepted (implemented 2026-11-30)
- Date: 2026-11-30
- Amends: [ADR-0027](0027-declarative-request-validation.md) (tier 1 stays DataAnnotations; Elarion adds two attributes
  of that vocabulary)
- Related: [ADR-0100](0100-the-schema-exports-constants-presets-and-limits.md) (`rpcLimits`, which lists the new keyword)

## Context

An application that bounds a `decimal` request member — a length in a `numeric(4,1)` column, an amount in a
`numeric(18,2)` one — could not declare it from the decimal it already has:

- **Bounds.** C# admits no `decimal` attribute argument. The BCL `RangeAttribute` takes a decimal bound as text
  (`[Range(typeof(decimal), "1", "999.9")]`) or as a `double`. Both are a second copy of the decimal constant the
  handler and the domain read, kept equal by a test; the `double` cannot even hold every bound
  (`9_999_999_999_999_999.99` rounds up to `1e16`, so the copy must be set one step lower on purpose).
- **Scale.** DataAnnotations has no rule for "at most N decimal places". A database rounds a digit beyond a column's
  scale silently on write, so applications checked it in the handler (tier 2), where it never reaches the exported
  schema, the OpenAPI document or the generated Zod client; the client accepted `30.25` and the server refused it.
  `RegularExpressionAttribute` cannot stand in: it reads the value with the current culture and counts trailing zeros.

ADR-0027 made DataAnnotations the one tier-1 vocabulary and the repository rules said "no Elarion validation
attribute", to keep a second rule language (FluentValidation, an Elarion DSL) out. Both gaps are holes in that
vocabulary, not a second language.

## Decision

1. **Two attributes in `Elarion.Abstractions.Validation`**, both ordinary `ValidationAttribute`s, so the generated
   validation metadata constructs them like any other and `Validator.TryValidateObject` runs them too. They live in
   Abstractions, beside `IRequestValidator`, because request types reference Abstractions and the JSON-RPC exporter
   and the OpenAPI package must recognise them; they have no dependency beyond the BCL.
2. **`[DecimalRange(typeof(T), nameof(T.Min), nameof(T.Max))]` is a `RangeAttribute`.** It names two static `decimal`
   members — a `const decimal` (which the compiler emits as a `static readonly` field), a `static readonly` field or a
   static property, public or not — reads them once when it is created, and passes them to the
   `Range(typeof(decimal), …)` base as invariant text. It compares as decimals itself (overriding `IsValid`), so it
   needs no `TypeConverter`, and inherits `null` passing, `ErrorMessage` and the exclusive flags. Because it is a
   `RangeAttribute`, every surface that reads `[Range]` reads it unchanged: the exporter writes the exact decimal as
   `minimum`/`maximum`, Microsoft's OpenAPI mapping does the same, the Zod client checks `.gte`/`.lte`. The constructor's
   `Type` parameter is annotated for the trimmer, so the named fields survive trimming. A name that is no static
   decimal member throws when the attribute is created — at the first validation of the type, and at the build-time
   schema export.
3. **`[MaxDecimalPlaces(n)]`** refuses a value with more than `n` decimal places (`decimal.Round(value, n) == value`,
   so trailing zeros do not count); `null` and integers pass, `double`/`float` are checked through `decimal`. It is
   exported as JSON Schema `multipleOf: 10^-n`, written as the exact decimal (`0.1`), by the JSON-RPC exporter (and so
   MCP input schemas) and by an OpenAPI schema transformer. The TypeScript generator emits Zod `.multipleOf(step)`,
   whose float-safe remainder accepts `30.3` for a step of `0.1`, and lists `multipleOf` in `rpcLimits`
   (ADR-0100) for a number input's `step`.
4. The repository rule becomes: no Elarion validation attribute for a rule DataAnnotations can express. A new one
   needs an ADR that shows the hole, as this one does.

## Consequences

- One declaration per bound: the decimal constant. The `double` twin and the test holding the two equal go away, and
  a money bound is exact.
- A decimal's scale is a tier-1 rule: the client refuses the same values, with the server's message.
- Every generated client's `RpcMemberLimits` interface gains a `multipleOf?: number` line; nothing else changes for a
  schema without the attribute.
- Bounds named by string are checked when the attribute is created, not by the compiler; `nameof` makes a typo a
  compile error, and the schema export fails the build on anything else. There is no analyzer for it.
- JavaScript numbers are doubles: a bound beyond 2^53 arrives in the client rounded, so the client's check is a
  convenience at that magnitude and the server stays the authority.

## Rejected alternatives

- **Text bounds with an analyzer that compares them with a constant.** Still two declarations; the analyzer only
  detects the drift the attribute removes.
- **Generator-resolved bounds** (the generator reads the constant and emits the text). The exporter and the OpenAPI
  document read attributes by reflection at build time, not generated code, so they would need the same resolution
  again; reading the member in the attribute serves every reader.
- **A scale rule as a `RegularExpressionAttribute` subclass.** Culture-dependent and blind to trailing zeros; and a
  pattern would reach the client as a string check on a number.
- **Exporting the scale as a vendor keyword (`x-elarion-scale`).** `multipleOf` is the standard keyword Zod, OpenAPI
  tools and MCP clients already apply.
- **Keeping the scale in the handler.** It is a single-member shape rule, the category tier 1 exists for; in the
  handler it never reaches a client.
