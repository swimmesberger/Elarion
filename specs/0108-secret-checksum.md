---
type: Specification
title: "Spec 0108: A checksum in new app password secrets"
description: "A new app password secret ends in six characters computed from the rest, so a secret scanner tells a real secret from text that looks like one without asking the server; secrets without a checksum, or with a wrong one, are verified as before."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-24T12:00:00Z }
status: stable
---
# Spec 0108: A checksum in new app password secrets

## Intent

The baseline is [The secret](../docs/capabilities/app-passwords.mdx#the-secret). A new secret is a prefix and 43 random
characters. A scanner that looks for leaked secrets finds the prefix and the length, and also finds examples, test data and
other text of that shape. It can not tell which one is real without sending it to the application.

After this change a new secret ends in a checksum of the rest, as the tokens of large code hosts do. A scanner, a commit
hook or a log filter computes it offline and reports real secrets only. The secrets that exist already stay valid
([ADR-0267](../docs/decisions/0267-a-new-secret-ends-in-a-checksum-a-scanner-can-check.md)).

## User scenarios

### A scanner checks a finding offline (P1)

Given the published pattern and rule, and a repository with a leaked secret and an example that only looks like one:

- When the scanner computes the checksum of both, then the leaked one matches and the example does not.
- When an application checks text of its own with `AppPasswordSecrets.HasValidChecksum`, then the answers are the same.

### A secret from before keeps working (P1)

Given an app password whose secret was issued without a checksum, and one an application moved over from a store of its own:

- When a client sends either, then it signs in as before.
- When either is rotated, then the successor's secret has a checksum.

## Requirements

- FR-001: A new secret MUST be the prefix, 43 characters that encode 256 random bits as base64url without padding, and a
  checksum of 6 characters, for creations and rotations and for `AppPasswordSecrets.Generate`.
- FR-002: The checksum MUST be the CRC-32 of ISO-HDLC (the one of zlib, gzip and PNG) over the ASCII bytes of everything
  before it, the prefix included, written as a number in base 62 with the digits `0-9A-Za-z`, padded with `0` on the left.
- FR-003: The whole secret MUST hold only `A-Z`, `a-z`, `0-9`, `_` and `-`.
- FR-004: `AppPasswordSecrets.HasValidChecksum` MUST be `true` for a text of the form of FR-001 whose checksum is right,
  whatever its prefix, and `false` for any other text.
- FR-005: Verification MUST NOT depend on the checksum: a stored secret without one, or whose last characters are a wrong
  one, MUST verify.
- FR-006: The stored hash MUST stay SHA-256 over the whole secret as sent, the checksum included.
- FR-007: The published page MUST give the form, a pattern for scanners, the rule of FR-002 and an example secret with its
  checksum.

## Success criteria

- SC-001: A scanner in any language checks a finding with its standard library and without a request.
- SC-002: Text that has the form by accident passes the check once in about four billion times.

## Out of scope

- Refusing or skipping the lookup of a secret because of its checksum.
- Registering a pattern with a scanning service. The application owns its prefix and registers it.
- A checksum that proves who issued a secret. Anyone can compute it.
- A checksum setting. Every new secret has one.

## Decisions

- [ADR-0267](../docs/decisions/0267-a-new-secret-ends-in-a-checksum-a-scanner-can-check.md): the format, and why
  verification ignores it.
