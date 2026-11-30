---
type: Research note
title: "Ical.Net's road from v4 to v6, and what Elarion.Calendars should take from it"
description: "Why Ical.Net broke its API in v5 and again in v6, grouped by root cause, the bug classes that keep returning in its issue tracker, and how Elarion.Calendars compares: where it avoids them, where it is exposed, and what to decide before 1.0."
generated: { by: claude-code/claude-opus-5-5, at: 2026-11-27T12:00:00Z }
status: draft
sources:
  - https://github.com/ical-org/ical.net/releases/tag/v5.0.0
  - https://github.com/ical-org/ical.net/releases/tag/v6.0.0-pre.1
  - https://github.com/ical-org/ical.net/releases/tag/v6.0.0-pre.2
  - https://github.com/ical-org/ical.net/blob/main/release-notes-v5.md
  - https://github.com/orgs/ical-org/discussions/606
  - https://github.com/ical-org/ical.net/issues/951
  - https://github.com/ical-org/ical.net/issues/981
  - https://github.com/ical-org/ical.net/issues/908
  - https://github.com/ical-org/ical.net/issues/720
  - https://github.com/ical-org/ical.net/issues/910
  - https://github.com/ical-org/ical.net/issues/867
  - https://github.com/ical-org/ical.net/issues/933
  - https://github.com/ical-org/ical.net/issues/677
  - https://github.com/ical-org/ical.net/issues/849
  - https://github.com/ical-org/ical.net/issues/857
  - https://github.com/ical-org/ical.net/issues/875
  - https://github.com/ical-org/ical.net/issues/883
  - https://github.com/ical-org/ical.net/issues/973
  - https://github.com/ical-org/ical.net/issues/1010
  - https://github.com/ical-org/ical.net/issues/976
  - https://github.com/ical-org/ical.net/issues/749
  - https://github.com/ical-org/ical.net/issues/792
  - https://github.com/ical-org/ical.net/issues/1006
  - https://github.com/ical-org/ical.net/issues/439
  - https://github.com/ical-org/ical.net/issues/866
  - https://github.com/ical-org/ical.net/pull/1035
  - https://github.com/ical-org/ical.net/pull/1037
  - https://github.com/ical-org/ical.net/pull/1016
  - https://github.com/ical-org/ical.net/issues/1017
  - https://github.com/ical-org/ical.net/issues/985
  - https://github.com/ical-org/ical.net/issues/455
  - https://github.com/ical-org/ical.net/issues/924
  - https://github.com/ical-org/ical.net/issues/903
  - https://github.com/ical-org/ical.net/pull/809
  - https://github.com/ical-org/ical.net/pull/854
  - https://github.com/ical-org/ical.net/pull/901
  - https://github.com/ical-org/ical.net/pull/929
  - https://github.com/ical-org/ical.net/pull/930
  - https://github.com/ical-org/ical.net/pull/959
  - https://github.com/ical-org/ical.net/pull/977
  - https://github.com/ical-org/ical.net/pull/1039
---
# Ical.Net's road from v4 to v6, and what Elarion.Calendars should take from it

Ical.Net is the main .NET iCalendar library. v5.0.0 shipped on 2025-06-17 after 43 pre-releases
([v5.0.0](https://github.com/ical-org/ical.net/releases/tag/v5.0.0)). The maintainers planned v5 as a transitional
version and announced that v6 would break again
([discussion 606, 2025-06-02 roadmap](https://github.com/orgs/ical-org/discussions/606)). v6.0.0-pre.1 shipped on
2026-10-14 and pre.2 on 2026-10-31; v5.2.4 is the last v5 release
([pre.1](https://github.com/ical-org/ical.net/releases/tag/v6.0.0-pre.1),
[pre.2](https://github.com/ical-org/ical.net/releases/tag/v6.0.0-pre.2), [#951](https://github.com/ical-org/ical.net/issues/951)).
No milestone tracks v6; open work is spread over issues. This note reads both breaks by root cause, then compares them
with [ADR-0109](../decisions/0109-icalendar-model-reader-and-writer.md), [spec 0004](../../specs/0004-icalendar-files.md)
and `src/Elarion.Calendars/` as of 2026-11-27.

## 1. What is changing and why

**A date-time type that could be invalid or ambiguous.** `CalDateTime` was a mutable-feeling class that held a date,
a floating time, a UTC time or a zoned time, with arithmetic and comparison operators on top. Constructors allowed a
date with a `TZID`, which RFC 5545 forbids ([#933](https://github.com/ical-org/ical.net/issues/933)). Adding one day
and adding a 24-hour duration gave different results across DST ([#849](https://github.com/ical-org/ical.net/issues/849)).
Equality meant "same fields" while comparison needed "same instant", and the maintainers could not agree which one
`Equals` should be ([discussion 606, 2025-01-17](https://github.com/orgs/ical-org/discussions/606)). v6 removes the
arithmetic ([#930](https://github.com/ical-org/ical.net/pull/930), [#677](https://github.com/ical-org/ical.net/issues/677)),
removes `Value`, `AsUtc` and `ToTimeZone`, and keeps only unambiguous constructors
([pre.1 notes](https://github.com/ical-org/ical.net/releases/tag/v6.0.0-pre.1)). A request to make it a readonly
struct was also raised ([#857](https://github.com/ical-org/ical.net/issues/857)).

**Time zones and evaluation moved onto NodaTime.** v5 already depended on NodaTime. v6 evaluates every occurrence as
a NodaTime `ZonedDateTime` ([#854](https://github.com/ical-org/ical.net/pull/854)) and resolves zones through a
`Calendar`-scoped `IDateTimeZoneProvider` that falls back to the file's `VTIMEZONE`s
([#959](https://github.com/ical-org/ical.net/pull/959)). The roadmap had said NodaTime should stay internal
([discussion 606, 2025-06-02](https://github.com/orgs/ical-org/discussions/606)); removing the arithmetic now pushes
users to NodaTime for date math ([#930](https://github.com/ical-org/ical.net/pull/930)). `Occurrence.Period` became
`Occurrence.Start` and `End`.

**A recurrence engine built on a mutable seed.** The old evaluator incremented a seed date-time and took later
times of day from it. A time moved out of a DST gap stayed in the seed and shifted every later occurrence by an hour
([#1016](https://github.com/ical-org/ical.net/pull/1016)). v6 has a new evaluator
([#901](https://github.com/ical-org/ical.net/pull/901)); its tests exposed cases where `DTSTART` is not at the start of
an interval ([#924](https://github.com/ical-org/ical.net/issues/924)).

**Multiple RRULEs and EXRULE.** RFC 5545 says `RRULE` SHOULD NOT occur more than once and deprecates `EXRULE`. v6
drops both ([#910](https://github.com/ical-org/ical.net/issues/910), [#929](https://github.com/ical-org/ical.net/pull/929),
[#867](https://github.com/ical-org/ical.net/issues/867)), arguing that Google and Outlook support neither EXRULE.

**Regex- and culture-sensitive parsing.** Parsing failed under `ar-SA` and `he-IL`
([#792](https://github.com/ical-org/ical.net/issues/792)); v5.2.3 stopped culture-specific string handling
([release notes](https://github.com/ical-org/ical.net/blob/main/release-notes-v5.md)). Replacing the regex parser with
span parsers is open ([#908](https://github.com/ical-org/ical.net/issues/908)).

**Serialization through strings.** Serializers built nested `StringBuilder`s even when writing to a stream. v6 adds a
UTF-8 serializer and removes string constructors and `SerializeToString`
([#973](https://github.com/ical-org/ical.net/issues/973)).

**A layered, mutable object model and a wide public surface.** Every property stores `List<object>`, with `Value` and
`Values` getters and proxy collections; a maintainer calls it "too complicated and layered", but not a v6 item
([#981](https://github.com/ical-org/ical.net/issues/981)). Aliases (`DtStart`/`Start`/`StartTime`) are still open
([#720](https://github.com/ical-org/ical.net/issues/720)). Making evaluators and `Occurrence` constructors internal is
an open v6 PR ([#1039](https://github.com/ical-org/ical.net/pull/1039)). Rule validation before evaluation is open
([#903](https://github.com/ical-org/ical.net/issues/903)).

**Reflection.** The library instantiates types with `Activator.CreateInstance`. Under full trimming and NativeAOT it
silently replaced parsed UIDs and miscounted occurrences. The fix is an open PR
([#977](https://github.com/ical-org/ical.net/pull/977)); no release declares trim or AOT compatibility.

## 2. Recurring bug classes

- **DST.** Hourly rules across a change hung or misbehaved ([#875](https://github.com/ical-org/ical.net/issues/875),
  [#1017](https://github.com/ical-org/ical.net/issues/1017)); an end across the autumn change was an hour short
  ([#883](https://github.com/ical-org/ical.net/issues/883)); the gap leaked into later instances
  ([#1016](https://github.com/ical-org/ical.net/pull/1016)).
- **COUNT and duplicates.** A repeated `BYMONTH` value yields duplicate candidates that consume `COUNT`
  ([#985](https://github.com/ical-org/ical.net/issues/985), open). Deduplication assumed duplicates are adjacent,
  because `Equals` and `CompareTo` disagree on `Period` and `Occurrence`
  ([#866](https://github.com/ical-org/ical.net/issues/866), fix open in [#1035](https://github.com/ical-org/ical.net/pull/1035)).
- **Window boundaries.** Occurrences that began before the window start but still run were dropped
  ([#1037](https://github.com/ical-org/ical.net/pull/1037), open; an earlier fix is in the v5 release notes).
- **Time-zone generation.** `VTIMEZONE` built from `TimeZoneInfo` had a wrong `TZOFFSETTO` in the southern hemisphere,
  reported in 2019 ([#439](https://github.com/ical-org/ical.net/issues/439)), closed without a code change, reported
  again in 2026 ([#1006](https://github.com/ical-org/ical.net/issues/1006)). Unknown ids such as "Customized Time Zone"
  crashed evaluation ([#749](https://github.com/ical-org/ical.net/issues/749)).
- **Escaping.** Backslash in TEXT was not escaped until 2026-10 ([#1010](https://github.com/ical-org/ical.net/issues/1010)).
- **Copying and equality.** `Copy<T>()` shared parameter collections with the original
  ([#976](https://github.com/ical-org/ical.net/issues/976)); v5 removed redundant `Equals` overrides as a breaking
  change ([v5.0.0](https://github.com/ical-org/ical.net/releases/tag/v5.0.0)).
- **Missing semantics.** `RANGE=THISANDFUTURE` has been open since 2019 ([#455](https://github.com/ical-org/ical.net/issues/455)).

## 3. Lessons for Elarion.Calendars

`tests/Elarion.Tests/Calendars/CalendarIcalNetRegressionTests.cs` already pins most of the bug classes above, citing
the issues. When this note was drafted, one case of the `#985` theory failed; the fix that followed is described below.

**Date-time type: mostly avoided.** `CalendarDateTime` (`src/Elarion.Calendars/CalendarDateTime.cs`) is a readonly
struct with four kinds, built only through `FromDate`, `Floating`, `Utc` and `Zoned`; a date cannot carry a zone. It
has no `IComparable` and no ordering operators, so the `Equals`-versus-`CompareTo` conflict cannot arise; equality is
documented as kind, value and zone id. `AddWallClock` and `WithValue` once let a `Date` gain a time of day, the
invalid state #933 removed; they now keep a date a date. Still exposed: `default(CalendarDateTime)` is a valid-looking date of 0001-01-01.
Equality compares `TimeZone.Id` while `ToString` prints the file's `TimeZoneId`, so equal values can print differently.

**No NodaTime, BCL types only: avoided by decision.** ADR-0109 decision 2 keeps the public types .NET's own. The cost
is the one the ADR names: results depend on system tzdata and ICU.

**Recurrence engine: the seed problem is avoided by construction.** `RuleEnumerator` computes each period from
`DTSTART` and the period index (`WallPeriod`), never from the previous instance, so a gap-shifted time cannot leak.
Zoned sub-daily rules step in elapsed UTC time (`ElapsedPeriod`), which avoids the #1017 hang; both are tested.
Window start: `CalendarRecurrence.AddSeries` starts enumerating at the window start minus the item's length minus two
days, and disables skipping when `COUNT` is set, which covers #1037. Durations add nominal days, then exact time
(`AddDuration`), and stated ends shift by wall-clock difference (`Shift`), which gives #883 its expected answer.

**COUNT and duplicates: was exposed, now fixed.** `CalendarRecurrence` deduplicates by a hash set of UTC keys, not by
adjacency, so #866 cannot happen. But the deduplication ran after `RuleEnumerator` had counted. `CalendarRecurrenceRule.TryList`
does not remove repeated values, and `RuleEnumerator.AddDays` builds the times of day as `BYHOUR × BYMINUTE ×
BYSECOND` without removing duplicates (likewise `AddSubDaily`). `BYHOUR=9,9` with `COUNT=12` therefore yields 7
occurrences instead of 12, and `BYSECOND=60`, clamped to 59, collided the same way with `BYSECOND=59`. The fix
removes equal candidates within a period before `BYSETPOS` and `COUNT` (`RuleEnumerator.RemoveDuplicates`), and the
test case now passes. Still true: two instances with different wall-clock times that map to the same UTC instant
through a DST gap (`BYHOUR=2,3` on the spring day) count twice and appear once.

**Multiple RRULEs: exposed, by choice.** `CalendarItem.RecurrenceRules` is an `IList<CalendarRecurrenceRule>`;
`AddSeries` enumerates each rule and merges them. This is the feature Ical.Net just removed. It works here, and the tree
keeps every RRULE either way, but the list shape is a public API decision that is cheap to make now and costly later.
EXRULE is read into `ExceptionRules` and applied (ADR-0109, amendment of 2026-11-27).

**Mutable typed model: exposed.** `CalendarItem` and its parts (`CalendarAttendee`, `CalendarOrganizer`,
`CalendarConference`) are classes with settable `IList` properties. There is no copy for a typed item, so a caller who
copies one by hand shares attendee and parameter lists, the shape of #976. The component tree does have a deep
`CalendarComponent.Clone()`, tested. Equality on items is reference equality, which is honest. `CalendarRecurrenceRule`
is a record whose `Equals` and `GetHashCode` compared `ToString()`, which allocated on every comparison, and a
caller-supplied `List<int>` mutated after `init` changed the hash; it now compares its fields and copies its `BY` lists.

**Parsing and culture: avoided.** No regex in the reader; parsing uses `CultureInfo.InvariantCulture` and
`ToUpperInvariant`; a test reads and writes under other cultures. The only regex is a source-generated name check in
`CalendarWriter.cs`.

**Writing: avoided.** `CalendarWriter` writes UTF-8 to a stream item by item; `ContentText.Escape` escapes backslash
first; `DTSTAMP` never comes from the clock. Writing `VTIMEZONE` from transitions rather than adjustment rules avoids
the #439/#1006 trap, and a southern-hemisphere test pins it. Unknown ids resolve through the file's `VTIMEZONE` or
report `calendar.unknown_time_zone` instead of throwing (#749).

**Trimming and AOT: avoided.** The package is `IsAotCompatible` with no reflection, the property Ical.Net still lacks.

**`THISANDFUTURE`: same gap, documented.** ADR-0109 reads it as a single-instance override and lists it out of scope.

**Public surface.** Ical.Net is spending a major version on aliases and on hiding types that never needed to be
public (#720, #1039). Elarion has small overlaps (`CalendarDateTime.IsDate` next to `Kind`, `Date` next to `Value`);
they are cheap, but each one is permanent after 1.0.

## 4. Recommendations

Change before 1.0:

1. Deduplicate candidates within a period before counting. Done: `RuleEnumerator.RemoveDuplicates`, pinned by the `BYHOUR=9,9` case.
2. Decide multiple RRULEs now: keep `RecurrenceRules` as a list and document merge-and-deduplicate semantics, or follow Ical.Net to one `RecurrenceRule?` with extras left in the tree and reported; either is fine, leaving it undecided is not. Done: the list stays, with union semantics, in ADR-0109 decision 8 and FR-031.
3. Make `AddWallClock` and `WithValue` keep a `Date` a date (reject or truncate a time of day), so the type cannot hold the state Ical.Net #933 removed. Done: both truncate to the date.
4. Give the typed items a deep copy (or make attendee, organizer and conference immutable records), because hand-copying shares lists, as Ical.Net #976 did. Done: `Clone()` on items, alarms, attendees, organizers and conferences, guarded by a test that fills every property.
5. Compare `CalendarRecurrenceRule` by its fields, not `ToString()`, and copy `BY` lists on `init`, so equality is cheap and the hash stable. Done.

Document:

6. Document that `CalendarDateTime` has no ordering on purpose, and what its equality means, because Ical.Net's ordering/equality split caused #866. Done: the type's remarks.
7. Document how `COUNT` interacts with instances that coincide in UTC after a DST gap. Done: the calendars page, pinned by a test.
8. Keep BCL-only types and the transition-built `VTIMEZONE` as they are: they are exactly where Ical.Net broke or failed. Done: ADR-0109's alternatives cite the evidence.
9. Keep `CalendarIcalNetRegressionTests.cs` as the place for new Ical.Net findings, one test per issue with its link. Done: its summary says so.
