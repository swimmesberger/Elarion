using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

// [Schedule] (spec 0069): a job's handler that declares it gets the schedule in its JobDescriptor, with the code that
// creates its command, and, without [JobKey], the job's name as its key (FR-013). The schedules the store could not run
// are build errors: ELJOB008 without [Job], ELJOB009 for a value that cannot be read, ELJOB010 for a command that cannot
// be created without a value. A value that is a configuration placeholder is checked when the host starts instead.
public sealed partial class HandlerRegistrationGenerator {
    internal const string ScheduleAttributeMetadataName = "Elarion.Abstractions.Jobs.ScheduleAttribute";

    // The shortest interval of a schedule; anything more often is a node timer's or an enqueue's.
    private static readonly TimeSpan MinimumScheduleInterval = TimeSpan.FromSeconds(10);

    // A job's schedule as declared: the values as written, placeholders included.
    internal sealed record JobScheduleInfo(string? Cron, string? TimeZone, string? Every, string? Enabled);

    internal static readonly DiagnosticDescriptor ScheduleWithoutJobDescriptor = new(
        "ELJOB008",
        "[Schedule] is not on a job's handler",
        "'{0}' declares [Schedule], but {1}; a schedule enqueues a job: add [Job(\"name\")] to the handler of a command, "
        + "or use [NodeTimer] for work that runs on every node",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ScheduleValueDescriptor = new(
        "ELJOB009",
        "Schedule cannot be used",
        "Handler '{0}' declares a schedule that cannot be used: {1}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ScheduleCommandDescriptor = new(
        "ELJOB010",
        "A schedule's command cannot be created",
        "Handler '{0}' declares [Schedule], but its command '{1}' cannot be created without a value: {2}. A schedule "
        + "enqueues the same command each time; give the command a constructor without parameters, or enqueue the job "
        + "with its values from code.",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    /// Reads <c>[Schedule]</c> of a job's handler; <paramref name="valid"/> turns false with <c>ELJOB009</c> or
    /// <c>ELJOB010</c>.
    /// </summary>
    private static JobScheduleInfo? ParseSchedule(
        AttributeData schedule,
        ClassDeclarationSyntax classDecl,
        ITypeSymbol requestType,
        string handlerFqn,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics,
        ref bool valid) {
        var location = AttributeLocation(schedule, classDecl);
        string? cron = null, timeZone = null, every = null, enabled = null;
        foreach (var named in schedule.NamedArguments)
            switch (named.Key) {
                case "Cron":
                    cron = named.Value.Value as string;
                    break;
                case "TimeZone":
                    timeZone = named.Value.Value as string;
                    break;
                case "Every":
                    every = named.Value.Value as string;
                    break;
                case "Enabled":
                    enabled = named.Value.Value as string;
                    break;
            }

        if (ScheduleProblem(cron, timeZone, every, enabled) is { } problem) {
            diagnostics.Add(DiagnosticInfo.Create(ScheduleValueDescriptor, location, handlerFqn, problem));
            valid = false;
        }

        if (CommandCreationProblem(requestType) is { } creation) {
            diagnostics.Add(DiagnosticInfo.Create(
                ScheduleCommandDescriptor, location, handlerFqn,
                requestType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), creation));
            valid = false;
        }

        return new JobScheduleInfo(cron, timeZone, every, enabled);
    }

    /// <summary>
    /// Why a schedule's values cannot be used, or <see langword="null"/> when they can or when a placeholder leaves the
    /// answer to the host's start (FR-005).
    /// </summary>
    internal static string? ScheduleProblem(string? cron, string? timeZone, string? every, string? enabled) {
        var hasCron = !IsBlank(cron);
        var hasEvery = !IsBlank(every);
        if (hasCron && hasEvery)
            return "it declares both Cron and Every; a schedule has one of them";

        if (!hasCron && !hasEvery)
            return "it declares neither Cron nor Every; give it a cron expression (Cron = \"0 3 * * *\") or an interval "
                   + "(Every = \"15m\")";

        if (hasEvery) {
            if (!IsBlank(timeZone))
                return "TimeZone belongs to Cron; Every counts time, which has no zone";

            if (!IsPlaceholder(every!)) {
                if (ParseDuration(every!.Trim()) is not { } interval)
                    return $"Every '{every}' cannot be read; use a TimeSpan (\"00:15:00\") or a number with ms, s, m, h "
                           + "or d (\"15m\")";

                if (interval < MinimumScheduleInterval)
                    return $"Every '{every}' is under ten seconds; work that often belongs to a node timer ([NodeTimer]) "
                           + "on every node, or to a job a caller enqueues when there is work";
            }
        }
        else {
            if (!IsPlaceholder(cron!) && CronProblem(cron!) is { } problem)
                return $"Cron '{cron}' cannot be read: {problem}";

            if (!IsBlank(timeZone) && !IsPlaceholder(timeZone!) && TimeZoneProblem(timeZone!.Trim()) is { } zone)
                return zone;
        }

        if (enabled is not null && !IsPlaceholder(enabled)
                                && !bool.TryParse(enabled.Trim(), out _))
            return $"Enabled '{enabled}' is neither true nor false; switch a schedule with a configuration placeholder "
                   + "(Enabled = \"${Jobs:Nightly:Enabled:-true}\")";

        return null;
    }

    // Why the command cannot be created by `new T()`, or null when it can; also a scheduled workflow's input (spec 0083,
    // FR-047).
    internal static string? CommandCreationProblem(ITypeSymbol requestType) {
        if (requestType is not INamedTypeSymbol type || type.IsAbstract)
            return "it is abstract";

        var parameterless = false;
        foreach (var constructor in type.InstanceConstructors)
            if (constructor.Parameters.Length == 0
                && constructor.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
                    or Accessibility.ProtectedOrInternal)
                parameterless = true;

        if (!parameterless)
            return "it has no accessible constructor without parameters";

        for (var current = type; current is not null; current = current.BaseType)
            foreach (var member in current.GetMembers())
                if (member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true })
                    return $"its member '{member.Name}' is required";

        return null;
    }

    /// <summary>
    /// <c>[Schedule]</c> on a class that is no handler the generator registers (<c>ELJOB008</c>). On a handler, the
    /// handler discovery reads it.
    /// </summary>
    private static EquatableArray<DiagnosticInfo> CheckScheduleSite(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type || ctx.Attributes.Length == 0)
            return EquatableArray<DiagnosticInfo>.Empty;

        if (!type.IsAbstract && !type.IsGenericType && HandlerShape.FindHandlerInterface(type) is not null
            && type.ContainingNamespace?.ToDisplayString() != "Elarion.Pipeline")
            return EquatableArray<DiagnosticInfo>.Empty;

        // A [Schedule] beside a misplaced [Job] is said by the [Job]'s diagnostic.
        if (FindAttribute(type, JobAttributeMetadataName) is not null)
            return EquatableArray<DiagnosticInfo>.Empty;

        // On a workflow the workflow generator reads it (spec 0083, FR-047).
        if (FindAttribute(type, WorkflowRegistrationGenerator.WorkflowAttributeMetadataName) is not null)
            return EquatableArray<DiagnosticInfo>.Empty;

        var attribute = ctx.Attributes[0];
        var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()
                       ?? type.Locations.FirstOrDefault();
        var reason = type.IsAbstract || type.IsGenericType
            ? "it is abstract or generic, and only a concrete handler class runs"
            : "it does not implement IHandler<TRequest, TResponse>";
        return ImmutableArray.Create(DiagnosticInfo.Create(
            ScheduleWithoutJobDescriptor, location, type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), reason));
    }

    private static void AppendJobSchedule(StringBuilder sb, HandlerInfo handler, JobInfo job) {
        if (job.Schedule is not { } schedule)
            return;

        const string jobs = "global::Elarion.Abstractions.Jobs";
        sb.AppendLine($"        Schedule = new {jobs}.JobSchedule");
        sb.AppendLine("        {");
        if (schedule.Cron is not null)
            sb.AppendLine($"            Cron = {FormatStringLiteral(schedule.Cron)},");
        if (schedule.TimeZone is not null)
            sb.AppendLine($"            TimeZone = {FormatStringLiteral(schedule.TimeZone)},");
        if (schedule.Every is not null)
            sb.AppendLine($"            Every = {FormatStringLiteral(schedule.Every)},");
        if (schedule.Enabled is not null)
            sb.AppendLine($"            Enabled = {FormatStringLiteral(schedule.Enabled)},");
        sb.AppendLine($"            CreateCommand = static () => new {handler.RequestFqn}(),");
        sb.AppendLine("        },");
    }

    private static bool IsBlank(string? value) {
        return value is null || value.Trim().Length == 0;
    }

    // A whole-value placeholder, "${key}" or "${key:-default}", as VariableSubstitution.IsPlaceholder reads it.
    internal static bool IsPlaceholder(string value) {
        return value.StartsWith("${", StringComparison.Ordinal) && value.EndsWith("}", StringComparison.Ordinal)
                                                                && value.IndexOf('}') == value.Length - 1;
    }

    // As Elarion.Scheduling.Durations.Parse reads it at run time: invariant TimeSpan text, or a number with ms, s, m, h
    // or d.
    internal static TimeSpan? ParseDuration(string value) {
        if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var parsed))
            return parsed;

        string number;
        double unit;
        if (value.EndsWith("ms", StringComparison.OrdinalIgnoreCase)) {
            number = value.Substring(0, value.Length - 2);
            unit = TimeSpan.TicksPerMillisecond;
        }
        else if (value.Length > 0) {
            number = value.Substring(0, value.Length - 1);
            switch (char.ToLowerInvariant(value[value.Length - 1])) {
                case 'd':
                    unit = TimeSpan.TicksPerDay;
                    break;
                case 'h':
                    unit = TimeSpan.TicksPerHour;
                    break;
                case 'm':
                    unit = TimeSpan.TicksPerMinute;
                    break;
                case 's':
                    unit = TimeSpan.TicksPerSecond;
                    break;
                default:
                    return null;
            }
        }
        else {
            return null;
        }

        if (number.Length == 0
            || !double.TryParse(number, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var amount))
            return null;

        return TimeSpan.FromTicks((long)(amount * unit));
    }

    // As CronExpression.Parse reads it: 5 or 6 fields of values, ranges, lists and steps, with names of months and days.
    internal static string? CronProblem(string expression) {
        var fields = expression.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length == 5)
            fields = new[] { "0" }.Concat(fields).ToArray();

        if (fields.Length != 6)
            return "it needs 5 or 6 space-separated fields (second minute hour day-of-month month day-of-week)";

        string[] months = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"];
        string[] days = ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"];
        return FieldProblem(fields[0], 0, 59, null)
               ?? FieldProblem(fields[1], 0, 59, null)
               ?? FieldProblem(fields[2], 0, 23, null)
               ?? FieldProblem(fields[3], 1, 31, null)
               ?? FieldProblem(fields[4], 1, 12, months)
               ?? FieldProblem(fields[5], 0, 7, days);
    }

    private static string? FieldProblem(string field, int min, int max, string[]? names) {
        foreach (var part in field.Split(',')) {
            var range = part;
            var slash = part.IndexOf('/');
            if (slash >= 0) {
                range = part.Substring(0, slash);
                if (!int.TryParse(part.Substring(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture,
                        out var step) || step <= 0)
                    return $"the step '{part}' is not a positive number";
            }

            if (range is "*" or "?")
                continue;

            var dash = range.IndexOf('-');
            if (dash >= 0) {
                if (CronValue(range.Substring(0, dash), min, max, names) is not { } from)
                    return ValueProblem(range.Substring(0, dash), min, max);

                if (CronValue(range.Substring(dash + 1), min, max, names) is not { } to)
                    return ValueProblem(range.Substring(dash + 1), min, max);

                if (to < from)
                    return $"the range '{part}' is inverted";
            }
            else if (CronValue(range, min, max, names) is null) {
                return ValueProblem(range, min, max);
            }
        }

        return null;
    }

    private static int? CronValue(string text, int min, int max, string[]? names) {
        if (names is not null)
            for (var i = 0; i < names.Length; i++)
                if (string.Equals(text, names[i], StringComparison.OrdinalIgnoreCase))
                    return min == 0 ? i : i + min;

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min
                                                                                                  && value <= max
            ? value
            : null;
    }

    private static string ValueProblem(string text, int min, int max) {
        return $"the value '{text}' is outside the range {min}-{max}";
    }

    // A time zone the machine that builds does not know. A compiler on .NET Framework knows Windows names only, where
    // the host on .NET knows IANA names too: there the host's start checks it instead.
    private static string? TimeZoneProblem(string id) {
        if (RuntimeInformation.FrameworkDescription.StartsWith(".NET Framework", StringComparison.Ordinal))
            return null;

        try {
            TimeZoneInfo.FindSystemTimeZoneById(id);
            return null;
        }
        catch (TimeZoneNotFoundException) {
            return $"the time zone '{id}' is not known; name an IANA time zone (\"Europe/Vienna\")";
        }
        catch (InvalidTimeZoneException) {
            return $"the time zone '{id}' cannot be read";
        }
    }
}
