using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PyCompat;

namespace EvChargerBooking;

/// <summary>One day's decision: book, ask or log, the text that goes with it, and for a booking the start it asks
/// for and the travel block that caused it (2.7.1: recorded, so the approval is written into that block).</summary>
public sealed record Decision(DateOnly Day, string Action, string Text, SlotStart? Start = null, JsonObject? Block = null);

/// <summary>The start a booking asks for, and why: a fixed one ([booking] start_time, or the car's start_time) used
/// exactly; or one from the end of the day's first travel block (2.7.0), which the form rounds up to its next start
/// time if it isn't one of them.</summary>
public sealed record SlotStart(string Time, string Why, bool FromBlock);

/// <summary>The day's first travel block: when it ends ("HH:MM", local), or why it gives no start (a clause such as
/// "is all day").</summary>
public sealed record FirstBlock(string? End, string? Problem);

/// <summary>A reply about a request: its day, start time, charge point, outcome and when it arrived.</summary>
public sealed record Reply(DateOnly Date, string Start, string? Point, string Outcome, string Received);

/// <summary>
/// The decisions, with no network: which days to book, what to ask, and what the approvals say. Kept apart from
/// Graph and the browser so every rule can be tested with plain data. A port of planner.py.
/// <para><b>The decision table</b>, for each day from today + notice_days for days_ahead days (weekdays only by
/// default):</para>
/// <code>
///     work plan says office, entry asks for a slot, not yet requested  -> book it
///     entry asks for a slot, work plan doesn't say office              -> ask, don't book
///     work plan says office, an entry that doesn't ask, not requested   -> nothing (logged)
///     already requested, work plan no longer says office                -> logged only, never raised
/// </code>
/// <para>It never cancels anything: cancelling means contacting whoever runs the chargers, which is left to you.
/// With work_plan = "" the work plan isn't read, and every day whose entry asks is booked.</para>
/// </summary>
public static partial class Planner
{
    // ---- the calendar ---------------------------------------------------------------------------------------

    /// <summary>The day's travel block (by default, a subject starting "Travel"). A renamed one still counts.</summary>
    public static bool IsEntry(Settings settings, string? subject) => PyRegex.Get(settings.Entry, true).IsMatch(subject ?? "");

    /// <summary>The entry asks for a slot (by default "EV" as a word, any case).</summary>
    public static bool Asks(Settings settings, string? subject) => PyRegex.Get(settings.Book, true).IsMatch(subject ?? "");

    internal static string? Subject(JsonObject item) => item["subject"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal static string StartText(JsonObject item) => (string)item["start"]!["dateTime"]!;

    /// <summary>Each day with an entry -> whether any of that day's entries asks for a slot.</summary>
    public static Dictionary<DateOnly, bool> EntryDays(Settings settings, IEnumerable<JsonObject> events)
    {
        var days = new Dictionary<DateOnly, bool>();
        foreach (var e in events)
        {
            if (!IsEntry(settings, Subject(e)))
                continue;
            var day = FromIsoDate(PyStr.Head(StartText(e), 10));
            days[day] = days.GetValueOrDefault(day) || Asks(settings, Subject(e));
        }
        return days;
    }

    /// <summary>Day -> the work plan's location types for it; any office segment makes it an office day.</summary>
    public static Dictionary<DateOnly, HashSet<string>> WorkPlanDays(IEnumerable<JsonObject> occurrences)
    {
        var days = new Dictionary<DateOnly, HashSet<string>>();
        foreach (var item in occurrences)
        {
            var day = FromIsoDate(PyStr.Head(StartText(item), 10));
            if (!days.TryGetValue(day, out var kinds))
                days[day] = kinds = [];
            kinds.Add(item.ContainsKey("workLocationType") ? (string)item["workLocationType"]! : "unknown");
        }
        return days;
    }

    /// <summary>The days considered: [start, end).</summary>
    public static (DateOnly Start, DateOnly End) Window(Settings settings, DateOnly today)
    {
        var start = today.AddDays(settings.NoticeDays);
        return (start, start.AddDays(settings.DaysAhead));
    }

    /// <summary>"Mon 16 Nov".</summary>
    public static string Label(DateOnly day) => PyTime.Strftime(day, "%a %d %b");

    // ---- the start (2.7.0) ------------------------------------------------------------------------------------

    /// <summary>Each day's first travel block (the earliest-starting entry matching [trigger] entry, in local time),
    /// and when it ends. Graph is asked for the settings' time zone, but a time given in another zone (UTC, say) is
    /// converted, summer time included.</summary>
    public static Dictionary<DateOnly, FirstBlock> FirstBlocks(Settings settings, IEnumerable<JsonObject> events) =>
        FirstEntries(settings, events).ToDictionary(kv => kv.Key, kv => BlockEnd(settings, kv.Value, kv.Key));

    /// <summary>Each day's first travel block itself (the earliest-starting entry matching [trigger] entry, in local
    /// time): the block that asks for the day's slot, and (2.7.1) the one the approval is written into.</summary>
    public static Dictionary<DateOnly, JsonObject> FirstEntries(Settings settings, IEnumerable<JsonObject> events)
    {
        var first = new Dictionary<DateOnly, (DateTime Start, JsonObject Event)>();
        foreach (var e in events)
        {
            if (!IsEntry(settings, Subject(e)) || LocalTime(e["start"], settings.Timezone) is not { } start)
                continue;
            var day = DateOnly.FromDateTime(start);
            if (!first.TryGetValue(day, out var seen) || start < seen.Start)
                first[day] = (start, e);
        }
        return first.ToDictionary(kv => kv.Key, kv => kv.Value.Event);
    }

    /// <summary>What the state records of the block that caused a booking (2.7.1), so the approval is written into
    /// that block: its event id, and its start and end in local time ("2026-12-14T13:00"; the end only when the
    /// calendar was read with ends, so without a fixed start).</summary>
    public static JsonObject BlockRecord(Settings settings, JsonObject block)
    {
        var record = new JsonObject { ["id"] = block["id"] is JsonValue id ? Py.Str(id) : null };
        if (LocalTime(block["start"], settings.Timezone) is { } start)
            record["start"] = Stamp(start);
        if (LocalTime(block["end"], settings.Timezone) is { } end)
            record["end"] = Stamp(end);
        return record;
    }

    private static string Stamp(DateTime time) => time.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);

    /// <summary>"07:00–08:00" (or "07:00" with no end): a block's times, for the log.</summary>
    public static string Times(Settings settings, JsonObject block)
    {
        var start = LocalTime(block["start"], settings.Timezone);
        var end = LocalTime(block["end"], settings.Timezone);
        var text = start?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "?";
        return end is null ? text : $"{text}–{end.Value.ToString("HH:mm", CultureInfo.InvariantCulture)}";
    }

    /// <summary>The travel block an approval for a day is written into (2.7.1): the block recorded when the day was
    /// booked, if it's still there at the same times and still a travel block; otherwise that day's first travel block.
    /// Moved says the recorded block wasn't found as it was. A later block that day (the journey home) is never
    /// chosen while an earlier one is there.</summary>
    public static (JsonObject? Block, bool Moved) BlockToRename(Settings settings, IEnumerable<JsonObject> events, DateOnly day, JsonObject? recorded)
    {
        var list = events.ToList();
        if (recorded?["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var id))
        {
            var same = list.FirstOrDefault(e => e["id"] is JsonValue v && Py.Str(v) == id && IsEntry(settings, Subject(e)));
            if (same is not null && SameTimes(settings, same, recorded))
                return (same, false);
        }
        return (FirstEntries(settings, list).GetValueOrDefault(day), recorded is not null);
    }

    private static bool SameTimes(Settings settings, JsonObject block, JsonObject recorded)
    {
        var now = BlockRecord(settings, block);
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (Text(now["start"]) != Text(recorded["start"]))
            return false;
        // The end is compared when both have one (a fixed start's calendar read has no ends).
        return Text(now["end"]) is not { } end || Text(recorded["end"]) is not { } was || end == was;
    }

    private static FirstBlock BlockEnd(Settings settings, JsonObject block, DateOnly day)
    {
        if (block["isAllDay"] is JsonValue all && all.TryGetValue<bool>(out var isAllDay) && isAllDay)
            return new FirstBlock(null, "is all day");
        if (LocalTime(block["end"], settings.Timezone) is not { } end)
            return new FirstBlock(null, "has no end time that can be read");
        if (end.Second > 0 || end.Millisecond > 0)
            end = end.AddMinutes(1);   // a part minute counts as the next one, so the slot never starts before it ends
        if (DateOnly.FromDateTime(end) != day)
            return new FirstBlock(null, "ends on another day");
        return new FirstBlock(end.ToString("HH:mm", CultureInfo.InvariantCulture), null);
    }

    /// <summary>A Graph dateTimeTimeZone ({"dateTime": "2026-07-14T10:00:00.0000000", "timeZone": "UTC"}) in the given
    /// Windows time zone; null if it can't be read. No timeZone means the zone Graph was asked for.</summary>
    public static DateTime? LocalTime(JsonNode? node, string zone)
    {
        if (node is not JsonObject o || o["dateTime"] is not JsonValue v || !v.TryGetValue<string>(out var text)
            || !DateTime.TryParseExact(text, ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return null;
        var from = o["timeZone"] is JsonValue z && z.TryGetValue<string>(out var name) && name.Length > 0 ? name : zone;
        if (string.Equals(from, zone, StringComparison.OrdinalIgnoreCase))
            return time;
        try
        {
            return TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(time, DateTimeKind.Unspecified), Zone(from), Zone(zone));
        }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            return null;
        }
    }

    private static TimeZoneInfo Zone(string name) =>
        name is "UTC" or "Etc/UTC" or "tzone://Microsoft/Utc" ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(name);

    /// <summary>"08:00" or "8:00" as minutes from midnight; null for anything else.</summary>
    public static int? Minutes(string text)
    {
        var m = ClockTime().Match(text);
        return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60 + int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : null;
    }

    [GeneratedRegex(@"\A\s*([01]?[0-9]|2[0-3]):([0-5][0-9])\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ClockTime();

    /// <summary>The first of the form's start times at or after a time (the earliest, whatever their order); null if
    /// none is. Choices that aren't times are ignored.</summary>
    public static string? RoundUp(string time, IEnumerable<string> choices)
    {
        var want = Minutes(time);
        return want is null ? null : choices
            .Select(c => (Text: c, At: Minutes(c)))
            .Where(c => c.At >= want)
            .OrderBy(c => c.At)
            .Select(c => c.Text)
            .FirstOrDefault();
    }

    /// <summary>The latest of the form's start times, for the messages.</summary>
    public static string? LastChoice(IEnumerable<string> choices) =>
        choices.Where(c => Minutes(c) is not null).OrderByDescending(c => Minutes(c)).FirstOrDefault();

    /// <summary>The start for a day: the fixed one when there is one; otherwise the end of the day's first travel
    /// block, rounded up to [form] start_choices when they're given. A problem (a clause: "the day's first Travel
    /// block is all day") when there's no start to use, so the day isn't booked.</summary>
    public static (SlotStart? Start, string? Problem) StartFor(Settings settings, SlotStart? fixedStart, FirstBlock? block)
    {
        if (fixedStart is not null)
            return (fixedStart, null);
        var first = $"the day's first {settings.Label}";
        if (block is null)
            return (null, $"there's no {settings.Label} to start the slot from");
        if (block.End is not { } end)
            return (null, $"{first} {block.Problem}, so there's no time to start the slot from");
        var why = $"from the {settings.Label} ending {end}";
        var choices = settings.Form.StartChoices;
        if (choices.Count == 0)
            return (new SlotStart(end, why, true), null);
        var chosen = RoundUp(end, choices);
        if (chosen is null)
            return (null, $"{first} ends at {end}, after the form's last start time ({LastChoice(choices)})");
        return (new SlotStart(chosen, Minutes(chosen) == Minutes(end) ? why : $"{why}, rounded up to the form's next start time", true), null);
    }

    public static List<Decision> Decide(Settings settings, DateOnly today, IReadOnlyDictionary<DateOnly, HashSet<string>> plan,
        IReadOnlyDictionary<DateOnly, bool> entries, JsonObject state, Func<DateOnly, (SlotStart? Start, string? Problem)>? startFor = null)
    {
        var (start, end) = Window(settings, today);
        var decisions = new List<Decision>();
        var wanted = PyStr.Lower(settings.WorkPlan);
        for (var day = start; day < end; day = day.AddDays(1))
        {
            if (settings.WeekdaysOnly && PyTime.Weekday(day) >= 5)
                continue;
            var kinds = plan.GetValueOrDefault(day);
            var office = settings.WorkPlan.Length == 0 || (kinds is not null && kinds.Any(k => PyStr.Lower(k) == wanted));
            var wants = entries.GetValueOrDefault(day);
            var requested = state.ContainsKey(PyTime.Iso(day));
            if (office && wants && !requested)
            {
                var (slot, problem) = startFor?.Invoke(day) ?? (null, null);
                if (problem is not null)
                    decisions.Add(new Decision(day, "ask", $"{Label(day)}: {settings.Label} says EV but {problem}: not booked "
                                                           + "(book it by hand with --start)."));
                else
                    // A fixed start is the same every day, so the dry run says it once (Runner.StartRule), not per day.
                    decisions.Add(new Decision(day, "book",
                        slot is { FromBlock: true } ? $"would book {Label(day)} at {slot.Time} ({slot.Why})" : $"would book {Label(day)}", slot));
            }
            else if (wants && !office && !requested)
            {
                var where = string.Join(", ", (kinds ?? ["nothing set"]).Order(PyStr.Order));
                decisions.Add(new Decision(day, "ask", $"{Label(day)}: {settings.Label} says EV but work plan says {where}. Book EV?"));
            }
            else if (office && !requested && entries.ContainsKey(day))
                decisions.Add(new Decision(day, "log",
                    $"{Label(day)}: {(settings.WorkPlan.Length > 0 ? settings.WorkPlan : "a")} day, {settings.Label} doesn't say EV: not booked"));
            else if (requested && !office)
                // Never raised: cancelling means contacting whoever runs the chargers, which is left to you.
                decisions.Add(new Decision(day, "log", $"{Label(day)}: EV requested, but work plan no longer says {settings.WorkPlan} (not raised)"));
        }
        return decisions;
    }

    public static DateOnly NextWorkingDay(DateOnly today)
    {
        var day = today.AddDays(1);
        while (PyTime.Weekday(day) >= 5)
            day = day.AddDays(1);
        return day;
    }

    // ---- approvals --------------------------------------------------------------------------------------------

    public static bool IsReply(Settings settings, JsonObject message) =>
        PyStr.Lower(Subject(message) ?? "").Contains(PyStr.Lower(settings.Approvals.Subject), StringComparison.Ordinal);

    /// <summary>The body as text: tags become spaces, entities are decoded, whitespace runs become one space.</summary>
    public static string BodyText(JsonObject message)
    {
        var content = message["body"] is JsonObject body && body.ContainsKey("content") ? (string?)body["content"] ?? "" : "";
        var text = PyRegex.Get("<[^>]+>").Sub(" ", content);
        return PyRegex.Get(@"\s+").Sub(" ", PyHtml.Unescape(text));
    }

    /// <summary>Date, start time, charge point and outcome from a reply. End Time is never read: in the process
    /// this was built for it carries the approval date, month first; the slot is slot_hours from the start.</summary>
    public static Reply? ParseReply(Settings settings, JsonObject message)
    {
        var rules = settings.Approvals;
        var text = BodyText(message);
        var day = PyRegex.Get(rules.Date, true).Search(text);
        var start = PyRegex.Get(rules.Start, true).Search(text);
        if (day is null || start is null)
            return null;
        var found = PyRegex.Get(rules.Point, true).Search(text);
        var point = found is null ? null : PyStr.Strip(Group1(found));
        if (string.IsNullOrEmpty(point))
        {
            var lower = PyStr.Lower(text);
            point = rules.ChargePoints.FirstOrDefault(p => lower.Contains(PyStr.Lower(p), StringComparison.Ordinal));
        }
        var subject = Subject(message) ?? "";
        var outcome = PyRegex.Get(rules.Approved, true).IsMatch(subject) ? "approved"
            : PyRegex.Get(rules.Declined, true).IsMatch(subject) ? "declined" : "other";
        return new Reply(FromIsoDate(Group1(day)), Group1(start), point, outcome,
            message.ContainsKey("receivedDateTime") ? (string?)message["receivedDateTime"] ?? "" : "");
    }

    /// <summary>match.group(1): IndexError if the pattern has no group, and Python's None for one that took no part
    /// (which the Python then fails on).</summary>
    private static string Group1(Match match)
    {
        if (match.Groups.Count < 2)
            throw new PyError("IndexError", "no such group");
        if (!match.Groups[1].Success)
            throw new PyError("TypeError", "a group that took no part in the match (None)");
        return match.Groups[1].Value;
    }

    /// <summary>The newest reply for each day from today on, in case a request was revised.</summary>
    public static SortedDictionary<DateOnly, Reply> LatestReplies(Settings settings, IEnumerable<JsonObject> messages, DateOnly today)
    {
        var latest = new SortedDictionary<DateOnly, Reply>();
        static string Received(JsonObject m) => m.ContainsKey("receivedDateTime") ? (string?)m["receivedDateTime"] ?? "" : "";
        // sorted(..., reverse=True) is stable: equal keys keep their order.
        foreach (var message in messages.Where(m => IsReply(settings, m)).OrderByDescending(Received, PyStr.Order))
        {
            var reply = ParseReply(settings, message);
            if (reply is not null && reply.Date >= today && !latest.ContainsKey(reply.Date))
                latest[reply.Date] = reply;
        }
        return latest;
    }

    /// <summary>The travel block's new subject once approved (by default "Travel; EV – Charger 1 (Rear), 08:00–12:00").</summary>
    public static string Renamed(Settings settings, Reply reply)
    {
        var start = StrpHourMinute(reply.Start);
        var ticks = (long)Math.Round(settings.SlotHours * 3600 * 1_000_000, MidpointRounding.ToEven) * 10;
        var end = start.Add(TimeSpan.FromTicks(ticks));
        return PyFormat.Format(settings.Approvals.Rename, new Dictionary<string, PyFormat.Value>
        {
            ["point"] = new(null, reply.Point ?? "None"),
            ["start"] = PyTime.Strftime(start, "%H:%M"),
            ["end"] = PyTime.Strftime(end, "%H:%M"),
            ["date"] = reply.Date,
        });
    }

    /// <summary>datetime.strptime(text, "%H:%M"): 1900-01-01 at that time, with Python's pattern and messages.</summary>
    internal static DateTime StrpHourMinute(string text)
    {
        var m = HourMinute().Match(text);
        if (!m.Success)
            throw new PyValueError($"time data {Py.ReprString(text)} does not match format '%H:%M'");
        if (m.Length != text.Length)
            throw new PyValueError($"unconverted data remains: {text[m.Length..]}");
        return new DateTime(1900, 1, 1, Digits(m.Groups[1].Value), Digits(m.Groups[2].Value), 0, DateTimeKind.Unspecified);
    }

    private static int Digits(string text) => text.Aggregate(0, (n, c) => n * 10 + (int)char.GetNumericValue(c));

    // _strptime's %H and %M (with \d as Python's: any decimal digit), matched from the start.
    [System.Text.RegularExpressions.GeneratedRegex(@"\A(2[0-3]|[0-1]\d|\d):([0-5]\d|\d)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex HourMinute();


    /// <summary>date.fromisoformat("yyyy-mm-dd"), with Python 3.14's messages.</summary>
    public static DateOnly FromIsoDate(string text)
    {
        if (text.Length != 10 || text[4] != '-' || text[7] != '-' || !text.Where((c, i) => i is not (4 or 7)).All(char.IsAsciiDigit))
            throw new PyValueError($"Invalid isoformat string: {Py.ReprString(text)}");
        var year = int.Parse(text[..4], CultureInfo.InvariantCulture);
        var month = int.Parse(text[5..7], CultureInfo.InvariantCulture);
        var day = int.Parse(text[8..], CultureInfo.InvariantCulture);
        if (year < 1)
            throw new PyValueError($"year {year} is out of range");
        if (month is < 1 or > 12)
            throw new PyValueError("month must be in 1..12");
        if (day < 1 || day > DateTime.DaysInMonth(year, month))
            throw new PyValueError($"day {day} must be in range 1..{DateTime.DaysInMonth(year, month)} for month {month} in year {year}");
        return new DateOnly(year, month, day);
    }
}

/// <summary>Any other Python exception the Python would have raised at the same point: its type name and str().</summary>
public sealed class PyError(string type, string message) : Exception(message)
{
    public string PythonType { get; } = type;
}
