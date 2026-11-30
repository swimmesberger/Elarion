using System.Collections;
using System.Reflection;
using AwesomeAssertions;
using Elarion.Calendars;
using Xunit;

namespace Elarion.Tests.Calendars;

/// <summary>
/// Deep copies of the typed model. Ical.Net's copy shared parameter collections with the original (its issue 976);
/// these tests fill every settable property, so a property added later without being copied fails them.
/// </summary>
public sealed class CalendarCloneTests {
    private static readonly HashSet<Type> MutableTypes = [
        typeof(CalendarOrganizer), typeof(CalendarAttendee), typeof(CalendarConference), typeof(CalendarAlarm),
        typeof(CalendarProperty), typeof(CalendarComponent), typeof(CalendarParameter),
    ];

    private static readonly TimeZoneInfo Vienna = TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna");

    [Fact]
    public void Event_Clone_CopiesEveryPropertyAndSharesNothingMutable() {
        var original = Fill(new CalendarEvent {
            End = CalendarDateTime.Zoned(new DateTime(2026, 3, 1, 10, 0, 0), Vienna),
            Duration = TimeSpan.FromHours(1),
            Transparency = CalendarTransparency.Transparent,
        });

        var copy = original.Clone();

        copy.Should().BeOfType<CalendarEvent>();
        AssertDeepCopy(original, copy, "event");
    }

    [Fact]
    public void Todo_Clone_CopiesEveryPropertyAndSharesNothingMutable() {
        var original = Fill(new CalendarTodo {
            Due = CalendarDateTime.FromDate(new DateOnly(2026, 3, 2)),
            Duration = TimeSpan.FromDays(1),
            Completed = new DateTimeOffset(2026, 3, 2, 8, 0, 0, TimeSpan.Zero),
            PercentComplete = 40,
        });

        CalendarItem copy = original.Clone();

        copy.Should().BeOfType<CalendarTodo>();
        AssertDeepCopy(original, copy, "todo");
    }

    [Fact]
    public void ChangingTheCopy_LeavesTheOriginalUnchanged() {
        var original = Fill(new CalendarEvent());

        var copy = original.Clone();
        copy.Attendees[0].ParticipationStatus = "DECLINED";
        copy.Attendees[0].AdditionalParameters[0].Values[0] = "changed";
        copy.Attendees.Add(new CalendarAttendee { Address = "mailto:c@example.com" });
        copy.Organizer!.CommonName = "Someone else";
        copy.Alarms[0].Trigger = TimeSpan.FromMinutes(-5);
        copy.Conferences[0].Features.Add("CHAT");
        copy.AdditionalProperties[0].RawValue = "changed";
        copy.Categories.Clear();

        original.Attendees.Should().HaveCount(1);
        original.Attendees[0].ParticipationStatus.Should().Be("ACCEPTED");
        original.Attendees[0].AdditionalParameters[0].Values[0].Should().Be("a");
        original.Organizer!.CommonName.Should().Be("Organizer");
        original.Alarms[0].Trigger.Should().Be(TimeSpan.FromMinutes(-15));
        original.Conferences[0].Features.Should().Equal("AUDIO", "VIDEO");
        original.AdditionalProperties[0].RawValue.Should().Be("value");
        original.Categories.Should().Equal("Work");
    }

    private static T Fill<T>(T item) where T : CalendarItem {
        var start = CalendarDateTime.Zoned(new DateTime(2026, 3, 1, 9, 0, 0), Vienna);
        item.Uid = "a@example.com";
        item.Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        item.Created = new DateTimeOffset(2025, 12, 1, 0, 0, 0, TimeSpan.Zero);
        item.LastModified = new DateTimeOffset(2025, 12, 2, 0, 0, 0, TimeSpan.Zero);
        item.Sequence = 2;
        item.Start = start;
        item.RecurrenceId = start;
        item.Summary = "Summary";
        item.Description = "Description";
        item.Location = "Location";
        item.Categories = ["Work"];
        item.Class = CalendarClassification.Private;
        item.Priority = 1;
        item.Url = new Uri("https://example.com/a");
        item.Geo = (48.2, 16.4);
        item.Organizer = new CalendarOrganizer {
            Address = "mailto:o@example.com", CommonName = "Organizer", AdditionalParameters = [new CalendarParameter("X-O", "o")],
        };
        item.Attendees = [
            new CalendarAttendee {
                Address = "mailto:a@example.com", CommonName = "A", Role = "CHAIR", ParticipationStatus = "ACCEPTED", Rsvp = true,
                UserType = "INDIVIDUAL", AdditionalParameters = [new CalendarParameter("X-A", "a")],
            },
        ];
        item.Status = "CONFIRMED";
        item.RecurrenceRules = [CalendarRecurrenceRuleOf("FREQ=WEEKLY;COUNT=3")];
        item.ExceptionRules = [CalendarRecurrenceRuleOf("FREQ=MONTHLY;COUNT=1")];
        item.RecurrenceDates = [start.AddWallClock(TimeSpan.FromDays(30))];
        item.RecurrencePeriods = [new CalendarPeriod { Start = start.AddWallClock(TimeSpan.FromDays(40)), Duration = TimeSpan.FromHours(2) }];
        item.ExceptionDates = [start.AddWallClock(TimeSpan.FromDays(7))];
        item.Alarms = [
            new CalendarAlarm {
                Action = CalendarAlarmAction.Email, ActionText = "EMAIL", Uid = "alarm", Trigger = TimeSpan.FromMinutes(-15),
                Related = CalendarAlarmRelation.End, AbsoluteTrigger = new DateTimeOffset(2026, 3, 1, 7, 0, 0, TimeSpan.Zero),
                Repeat = 2, RepeatInterval = TimeSpan.FromMinutes(5), Description = "Alarm", Summary = "Subject",
                Acknowledged = new DateTimeOffset(2026, 3, 1, 7, 1, 0, TimeSpan.Zero),
                AdditionalProperties = [new CalendarProperty("X-ALARM", "x")],
                AdditionalComponents = [new CalendarComponent("X-PART")],
            },
        ];
        item.Color = "teal";
        item.Conferences = [new CalendarConference { Uri = "https://meet.example.com/a", Features = ["AUDIO", "VIDEO"], Label = "Join" }];
        item.Comments = ["Comment"];
        item.Contacts = ["Contact"];
        item.Resources = ["Projector"];
        item.RelatedTo = ["b@example.com"];
        item.AdditionalProperties = [new CalendarProperty("X-VALUE", "value", new CalendarParameter("X-P", "p"))];
        item.AdditionalComponents = [new CalendarComponent("X-COMPONENT") { Properties = { new CalendarProperty("X-IN", "in") } }];
        return item;
    }

    private static CalendarRecurrenceRule CalendarRecurrenceRuleOf(string text) {
        CalendarRecurrenceRule.TryParse(text, out var rule).Should().BeTrue();
        return rule!;
    }

    private static void AssertDeepCopy(object original, object copy, string path) {
        var settable = original.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(static p => p.CanWrite);
        foreach (var property in settable) {
            var at = $"{path}.{property.Name}";
            var left = property.GetValue(original);
            var right = property.GetValue(copy);
            left.Should().NotBeNull($"the test fills {at}, so a copy that drops it shows");
            if (left is IList list) {
                list.Count.Should().BeGreaterThan(0, $"the test fills {at}");
                right.Should().NotBeSameAs(left, $"{at} must be a new list");
                var other = (IList)right!;
                other.Count.Should().Be(list.Count, at);
                for (var i = 0; i < list.Count; i++) AssertElement(list[i]!, other[i]!, $"{at}[{i}]");
            }
            else {
                AssertElement(left!, right!, at);
            }
        }
    }

    private static void AssertElement(object original, object copy, string path) {
        if (!MutableTypes.Contains(original.GetType())) {
            copy.Should().Be(original, path);
            return;
        }

        copy.Should().NotBeSameAs(original, $"{path} must be copied, not shared");
        if (original is CalendarProperty or CalendarComponent or CalendarParameter) return; // their own Clone is tested
        AssertDeepCopy(original, copy, path);
    }
}
