---
type: Architecture Decision Record
title: "ADR-0267: A new secret ends in a checksum a scanner can check"
description: "A new app password secret is the prefix, 43 random base64url characters and six base-62 characters of the CRC-32 over both, so a scanner tells a real secret from look-alikes offline; verification never reads the checksum, because secrets issued before and secrets moved over from another store have none."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-24T12:00:00Z }
status: stable
---
# ADR-0267: A new secret ends in a checksum a scanner can check

- Status: Accepted
- Date: 2026-12-24
- Amends: [ADR-0111](0111-caldav.md) (the form of a new secret; its hash and the lookup stay)
- Related: [ADR-0237](0237-an-api-token-is-an-app-password-cut-to-the-permissions-it-names.md) (the prefix a scanner
  knows), [spec 0108](../../specs/0108-secret-checksum.md)

## Context

A leaked secret is found by scanners: in commits, in logs, in packages. They match the prefix and the shape. Documentation,
test data and random identifiers match as well, and each match has to be looked at or sent to the application.

GitHub met this with a new format for its tokens
([Behind GitHub's new authentication token formats](https://github.blog/engineering/platform-security/behind-githubs-new-authentication-token-formats/)):
a prefix, and a 32-bit checksum in the last six characters, computed with CRC-32 and encoded in Base62 with leading zeros. The
stated aim is a check that needs no request and leaves practically no false positives. Its documentation for
[secret scanning partners](https://docs.github.com/en/code-security/secret-scanning/secret-scanning-partnership-program/secret-scanning-partner-program)
recommends the same to other issuers: a distinctive prefix, high entropy, a 32-bit checksum. The two pages do not say which
characters the checksum covers, or in which order the 62 digits stand. Somebody else can only check a format that says both.

## Decision

### 1. The form

```text
elap_ AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA 0ghnEZ
prefix 43 characters: 256 random bits, base64url  checksum
```

(without the spaces)

- **The checksum is CRC-32 as zlib computes it**, over the ASCII bytes of everything before it. Every language has that
  function in its standard library or next to it, which is the point: the check is for other people's tools.
- **It covers the prefix.** A checker takes the last six characters off and needs not know where a prefix ends, which
  matters where the prefix is a setting. A secret whose prefix was replaced does not pass.
- **It is written in base 62**, digits `0-9A-Za-z` in this order, the most significant first, padded with `0` to six. The
  secret keeps to the characters that fit into a URL path, and it now always ends in a letter or a digit, so a pattern can
  end at a word boundary. 32 bits need just under six digits, so the first is always `0` to `4`.
- The random part stays 256 bits. The checksum is computed from it, says nothing new about it, and adds no strength.

### 2. Verification does not look at it

- Secrets issued before have no checksum, and those an application moved over from its own store may look like anything. No
  length, prefix or character tells them apart from a new secret with a typing error. **A secret is refused because its hash
  is not stored, and for no reason in its text.**
- So a wrong checksum does not skip the lookup either. What it would save is one read of a unique index, for requests a rate
  limiter has to stop anyway, since an attacker can compute a checksum as well.
- The hash stays SHA-256 over the whole secret as sent. Rows, and the published way to move rows in, do not change.

### 3. The check is public

- `AppPasswordSecrets.HasValidChecksum(text)` answers for a text of any prefix, for a log filter or a test of the
  application's own. `AppPasswordSecrets.Generate(prefix)` makes the same form for an application with a store of its own.
- The published page holds the form, a pattern, the rule in a few lines of Python and an example to test an implementation
  with. **The format is a contract from the first secret on**: a scanner outside knows it, so a change needs another prefix.

## Consequences

- A new secret is six characters longer, 54 with the default prefix. Nothing stored grows.
- Old and new secrets carry the same prefix. A scanner that wants the old ones too keeps a second pattern without the check,
  until they are rotated.
- `false` means "not issued in this form", never "not valid". An application that refuses by it locks out its older clients.

## Rejected alternatives

- **Refusing a secret with a wrong checksum.** It would end credentials that work today.
- **Refusing it only for the length and prefix of a new secret.** A secret moved over from another store may have both,
  and the person who typed it would never learn why it stopped.
- **A checksum over the random part only.** The checker must then know every prefix in use.
- **CRC-32C**, which .NET computes in hardware. It is not in the standard library of most languages, and a hash over 48 bytes
  needs no hardware.
- **A part of SHA-256 or an HMAC.** A scanner needs protection from accident, not from forgery, and an HMAC needs a key.
- **The checksum in hexadecimal or base64url.** Eight characters, or a last character that may be `-`.
- **A new default prefix for secrets with a checksum.** Applications set their own prefix, and the checksum itself says which
  form a secret has.
- **A setting to leave it out.** Nobody needs a secret a scanner is worse at.
