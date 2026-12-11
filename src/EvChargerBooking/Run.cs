using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PyCompat;
using ReviewQueue;
using WinBackground;

namespace EvChargerBooking;

/// <summary>The work plan or calendar couldn't be read, so nothing was decided.</summary>
public sealed class CalendarError(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>booker(config, day, start) -> outcome text; the form by default. Tests and parity checks pass a fake.</summary>
public delegate string Booker(Settings settings, DateOnly day, SlotStart start);

/// <summary>What one run did: booked, failed, questions and the decisions (the Python's report dict).</summary>
public sealed class Report
{
    public List<string> Booked { get; } = [];
    public List<string> Failed { get; } = [];
    public List<string> Questions { get; } = [];
    public List<(string Date, string Action)> Decisions { get; } = [];

    /// <summary>Days whose request a pause held (Pausing): not submitted, not recorded; booked by the first run after.</summary>
    public List<string> Held { get; } = [];

    /// <summary>Travel blocks a pause kept from being renamed for their approval: renamed by the first run after.</summary>
    public int HeldRenames { get; set; }

    /// <summary>The report as Python's dict, keys in its order: booked, failed, questions, decisions.</summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["booked"] = Strings(Booked),
            ["failed"] = Strings(Failed),
            ["questions"] = Strings(Questions),
            ["decisions"] = new JsonArray(Decisions.Select(d => (JsonNode)new JsonObject { ["date"] = d.Date, ["action"] = d.Action }).ToArray()),
        };
        if (Held.Count > 0 || HeldRenames > 0)   // only when a pause held something, so the report is otherwise as it was
            json["held"] = new JsonObject { ["booked"] = Strings(Held), ["renames"] = HeldRenames };
        return json;
    }

    internal static JsonArray Strings(IEnumerable<string> items) => new(items.Select(i => (JsonNode)JsonValue.Create(i)).ToArray());
}

/// <summary>
/// One run: read the calendar, book what's asked for, apply the approvals, and report the questions. A port of run.py.
/// <para><b>Questions</b> are the things only you can decide: an entry asking for a slot on a day the work plan
/// doesn't say office, a booking that failed, a request declined, or the next working day's request still unapproved.
/// A scheduled run notifies them (one Windows notification) and passes them to the after_run hook, so another system
/// can queue them too:</para>
/// <code>{"config": "...", "questions": ["Thu 26 Nov: Travel block says EV but work plan says remote. Book EV?"],
///  "booked": ["2026-11-26"], "failed": [], "summary": "1 booked, 1 question"}</code>
/// <para>The hook runs after every run that isn't a dry run, questions or not: each run's questions replace the last
/// run's, so an empty list means the earlier ones are settled. It runs from the settings file's folder.</para>
/// <para>Nothing is ever cancelled.</para>
/// </summary>
public static class Runner
{
    /// <summary>Where a scheduled run learns of the last wake or logon: the machine's when null. Tests set their own,
    /// so nothing depends on when the test machine woke.</summary>
    public static Settling? SettleSource { get; set; }

    /// <summary>The words FailureText adds to a failure's log line: " (in EvChargerBooking.State.Save)" for an access
    /// denied or sharing error that names no file; "" otherwise.</summary>
    internal static string Origin(Exception error)
    {
        var plain = $"{error.GetType().Name}: {error.Message}";
        var line = FailureText.Line(error);
        return line.Length > plain.Length && line.StartsWith(plain, StringComparison.Ordinal) ? line[plain.Length..] : "";
    }

    public static string Summary(int booked, int failed, int questions) => $"{booked} booked, {failed} failed, {questions} question(s)";

    public static string Summary(Report report) => Summary(report.Booked.Count, report.Failed.Count, report.Questions.Count)
        + (report.Held.Count + report.HeldRenames == 0 ? ""
            : $"; paused: would {string.Join(", ", new[] { (report.Held.Count, "book"), (report.HeldRenames, "rename") }.Where(h => h.Item1 > 0).Select(h => $"{h.Item2} {h.Item1}"))}, nothing sent");

    /// <summary>Python's type(error).__name__, for "FormError: …" in a failed booking's outcome.</summary>
    public static string PythonType(Exception error) => error switch
    {
        PyError e => e.PythonType,
        PyValueError => "ValueError",
        PyKeyError => "KeyError",
        TimeoutException => "TimeoutError",
        M365Graph.SignInNeededException => "SignInNeeded",
        FileNotFoundException or DirectoryNotFoundException => "FileNotFoundError",
        UnauthorizedAccessException => "PermissionError",
        IOException => "OSError",
        System.Text.Json.JsonException => "JSONDecodeError",
        _ => error.GetType().Name,
    };

    /// <summary>apply_approvals(): write each approved charge point into the travel block that caused that day's
    /// booking (2.7.1; before, the day's block starting before morning_before), and return the questions.</summary>
    public static List<string> ApplyApprovals(Settings settings, IOutlook outlook, DateOnly today, bool dryRun, Action<string> log,
        Pausing? pause = null, Report? report = null)
    {
        var rules = settings.Approvals;
        if (!rules.Enabled)
            return [];
        var state = State.Load(settings.StateFile);   // re-read: a booking just now adds to it
        var questions = new List<string>();
        string? problem = null;
        try
        {
            var messages = outlook.MessagesFrom(rules.Sender, today.AddDays(-rules.LookBackDays));
            foreach (var (day, reply) in Planner.LatestReplies(settings, messages, today))
            {
                var label = Planner.Label(day);
                if (reply.Outcome == "declined")
                {
                    questions.Add($"{label}: EV request DECLINED.");
                    continue;
                }
                if (reply.Outcome != "approved" || string.IsNullOrEmpty(reply.Point))
                    continue;
                var subject = Planner.Renamed(settings, reply);
                var key = PyTime.Iso(day);
                if (state[key] is not JsonObject entry)
                    state[key] = entry = [];
                entry["approved"] = reply.Point;
                var events = outlook.Events(day, day.AddDays(1));
                // 2.7.1: the block that caused the booking (recorded when it was booked), whenever it starts; if it's
                // gone or moved, the day's first travel block. Never a later one (the journey home).
                var recorded = entry["block"] as JsonObject;
                var (found, moved) = Planner.BlockToRename(settings, events, day, recorded);
                if (found is null)
                {
                    if (recorded is null)
                    {
                        // Usually a day you're no longer going in. Cancelling is left to you, so it isn't raised.
                        log($"{label}: EV approved ({reply.Point}) but no {settings.Label} that day to update (not raised)");
                        continue;
                    }
                    // The block that asked for the slot has gone, and there's no other: nothing is guessed at.
                    log($"{label}: EV approved ({reply.Point}) but the {settings.Label} that asked for it has gone, and there's no other that day: not updated");
                    questions.Add($"{label}: EV approved ({reply.Point}), but the {settings.Label} that asked for it has gone and "
                                  + $"there's no other {settings.Label} that day, so the calendar wasn't updated. If you're still going in, "
                                  + "put the block back; if not, cancel the slot with Facilities.");
                    continue;
                }
                if (Planner.Subject(found) == subject)
                    continue;
                if (moved)   // said only when there's something to update, not on every run after
                    log($"{label}: the {settings.Label} that asked for the slot has moved or gone; the day's first ({Planner.Times(settings, found)}) is updated instead");
                if (dryRun)
                {
                    log($"would update {label} {settings.Label} -> {subject}");
                    continue;
                }
                var id = found["id"] ?? throw new PyKeyError("id");
                // The pause gate: a rename held is left for the first run after the pause, which still finds it needed.
                if (pause?.Holds(Pausing.Rename) == true)
                {
                    log($"{label}: {settings.Label} -> {subject} held while paused (nothing sent)");
                    if (report is not null)
                        report.HeldRenames++;
                    continue;
                }
                try
                {
                    outlook.Rename(Py.Str(id), subject, rules.SetLocation ? reply.Point : null);
                }
                catch (M365Graph.GraphDeliveryUnknownException error)
                {
                    // Sent once: it may have been applied. Not resent; the next run re-reads the entry and renames it
                    // only if it still needs it. The other days carry on.
                    log($"{label}: renaming the {settings.Label} may not have worked (not sent again): {error.Message}");
                    questions.Add($"{label}: renaming the {settings.Label} to \"{subject}\" may or may not have worked "
                                  + "(Microsoft didn't confirm). Check the entry; the next run renames it only if it still needs it.");
                    continue;
                }
                log($"updated {label} {settings.Label} -> {subject}");
            }
        }
        catch (Exception error) when (error is not WriteRefusedException)
        {
            // Keep what was read before it failed (an approval recorded is never lost), and say so.
            log($"FAILED applying approvals: {error.Message}");
            problem = $"Couldn't read the approval emails: {PyStr.Head(error.Message, 120)}";
        }
        if (problem is not null)
            questions.Add(problem);
        else if (rules.ChaseNextWorkingDay)
        {
            var nearest = Planner.NextWorkingDay(today);
            if (state[PyTime.Iso(nearest)] is JsonObject entry && entry.Count > 0 && !Py.Truthy(entry["approved"]))
                questions.Add($"{Planner.Label(nearest)}: EV requested but not approved yet.");
        }
        if (!dryRun)
            State.Save(settings.StateFile, state);
        return questions;
    }

    /// <summary>plan(): the decisions for the window, from the work plan, the calendar and the state file.</summary>
    public static List<Decision> Plan(Settings settings, IOutlook outlook, DateOnly today)
    {
        var (start, end) = Planner.Window(settings, today);
        Dictionary<DateOnly, HashSet<string>> workPlan;
        Dictionary<DateOnly, bool> entries;
        List<JsonObject> events;
        try
        {
            workPlan = settings.WorkPlan.Length > 0 ? Planner.WorkPlanDays(outlook.WorkPlan(start, end)) : [];
            events = outlook.Events(start, end);
            entries = Planner.EntryDays(settings, events);
        }
        // A sign-in needed isn't a calendar problem: a scheduled run notifies "needs a sign-in", which says what to do.
        catch (Exception error) when (error is not WriteRefusedException and not M365Graph.SignInNeededException)
        {
            throw new CalendarError($"Couldn't read the work plan or calendar: {error.Message}", error);
        }
        // 2.7.0: a fixed start (settings, or the car's) for every day; otherwise each day's first travel block's end.
        var fixedStart = Form.FixedStart(settings, Car(settings));
        var blocks = fixedStart is null ? Planner.FirstBlocks(settings, events) : [];
        // 2.7.1: each booking records the block that caused it (the day's first), so the approval is written into it.
        var first = Planner.FirstEntries(settings, events);
        return Planner.Decide(settings, today, workPlan, entries, State.Load(settings.StateFile),
                day => Planner.StartFor(settings, fixedStart, blocks.GetValueOrDefault(day)))
            .Select(d => d.Action == "book" && first.GetValueOrDefault(d.Day) is { } block ? d with { Block = Planner.BlockRecord(settings, block) } : d)
            .ToList();
    }

    /// <summary>How new requests' start is chosen, in a line: the dry run's first line and status's last.</summary>
    public static string StartRule(Settings settings)
    {
        if (Form.FixedStart(settings, Car(settings)) is { } fixedStart)
            return $"Start: {fixedStart.Time} every day ({fixedStart.Why}).";
        return $"Start: when the day's first {settings.Label} ends, "
               + (settings.Form.StartChoices.Count > 0 ? "rounded up to the form's next start time ([form] start_choices)."
                   : "rounded up to the form's next start time when it's filled in.");
    }

    /// <summary>run(): booker(settings, day) -> outcome text; the form (through the submit door) by default.</summary>
    public static Report Run(Settings settings, IOutlook outlook, DateOnly today, bool dryRun, bool approvalsOnly, Action<string> log,
        Booker booker, Func<DateTime> now, Pausing? pause = null)
    {
        pause = dryRun ? null : pause;
        var report = new Report();
        if (!approvalsOnly)
        {
            foreach (var decision in Plan(settings, outlook, today))
            {
                report.Decisions.Add((PyTime.Iso(decision.Day), decision.Action));
                if (decision.Action == "ask")
                    report.Questions.Add(decision.Text);
                else if (decision.Action == "log")
                    log(decision.Text);
                else if (dryRun)
                    log(decision.Text);
                else
                    Book(settings, decision.Day, decision.Start ?? new SlotStart(Form.StartTime(settings, Car(settings)), "from settings", false),
                        decision.Block, report, log, booker, now, pause);
            }
        }
        report.Questions.AddRange(ApplyApprovals(settings, outlook, today, dryRun, log, pause, report));
        foreach (var question in report.Questions)
            log($"ask: {question}");
        if (!dryRun)
            PruneScreenshots(settings, today, log);
        return report;
    }

    /// <summary>2.2.0: delete the screenshots of days more than keep_screenshots_days past ("2026-11-26-submitted.png",
    /// "-preview", "-after-submit"). Only files named that way; a file that can't be deleted is left for next time.</summary>
    public static int PruneScreenshots(Settings settings, DateOnly today, Action<string> log)
    {
        if (!Directory.Exists(settings.Screenshots))
            return 0;
        var cutoff = today.AddDays(-settings.KeepScreenshotsDays);
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(settings.Screenshots, "*.png"))
        {
            var name = System.IO.Path.GetFileName(file);
            var match = System.Text.RegularExpressions.Regex.Match(name, @"^(\d{4}-\d{2}-\d{2})-(preview|submitted|after-submit)\.png$");
            if (!match.Success || !DateOnly.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var day) || day >= cutoff)
                continue;
            try
            {
                File.Delete(file);
                removed++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        if (removed > 0)
            log($"screenshots: {removed} removed (days before {PyTime.Iso(cutoff)})");
        return removed;
    }

    private static void Book(Settings settings, DateOnly day, SlotStart start, JsonObject? block, Report report, Action<string> log, Booker booker,
        Func<DateTime> now, Pausing? pause)
    {
        var label = Planner.Label(day);
        // The pause gate, before anything is recorded: a request held isn't in the state file, so the first run after
        // the pause books the day if it's still ahead and still asks for one.
        if (pause?.Holds(Pausing.Submission) == true)
        {
            log($"book {label}: held while paused (nothing submitted)");
            report.Held.Add(PyTime.Iso(day));
            return;
        }
        if (start.FromBlock)
            log($"book {label} at {start.Time} ({start.Why})");
        string outcome;
        JsonNode? before;
        try
        {
            // first, so it's never sent twice
            before = State.RecordSubmission(settings.StateFile, day, start.Time, now(), start.FromBlock ? start.Why : null, block);
        }
        catch (Exception error)
        {
            outcome = $"Not submitted: couldn't record it in the state file first. {PythonType(error)}: {error.Message}";
            log($"book {label}: {outcome}");
            report.Failed.Add(PyTime.Iso(day));
            report.Questions.Add($"{label}: booking FAILED. {PyStr.Head(outcome, 120)}");
            return;
        }
        try
        {
            outcome = booker(settings, day, start);
        }
        catch (WriteRefusedException)
        {
            // A refusing door sent nothing: take the record off (if it can be), and let the refusal through as before.
            try
            {
                State.UndoSubmission(settings.StateFile, day, before);
            }
            catch (Exception)
            {
            }
            throw;
        }
        catch (Exception error)
        {
            outcome = $"{PythonType(error)}: {error.Message}";
        }
        log($"book {label}: {outcome}");
        if (outcome.StartsWith("Submitted", StringComparison.Ordinal))
        {
            report.Booked.Add(PyTime.Iso(day));
            return;
        }
        report.Failed.Add(PyTime.Iso(day));
        if (outcome.StartsWith(Form.Unconfirmed, StringComparison.Ordinal))   // it may have gone: keep the record
        {
            report.Questions.Add($"{label}: clicked Submit but saw no confirmation, so the request may have gone. "
                                 + "It stays marked as requested and won't be sent again: check for Facilities' email, "
                                 + "and if it didn't go through, book it by hand (--force).");
            return;
        }
        var question = $"{label}: booking FAILED. {PyStr.Head(outcome, 120)}";
        try
        {
            State.UndoSubmission(settings.StateFile, day, before);
        }
        catch (Exception error)
        {
            log($"book {label}: couldn't take it off the state file ({PythonType(error)}: {error.Message}), so it stays "
                + "marked as requested and won't be tried again by itself");
            question += " It's still marked as requested, so it won't be retried: book it by hand (--force).";
        }
        report.Questions.Add(question);
    }

    private static JsonObject Car(Settings settings)
    {
        try
        {
            return Form.Car(settings);
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>The real booker: the form, headless or not, through the given submit door.</summary>
    public static Booker FormBooker(SubmitDoor door, bool headless, FormOptions? options = null) =>
        (settings, day, start) => Form.Book(settings, day, door, submit: true, headless: headless, start: start.Time, options, roundUp: start.FromBlock);

    /// <summary>The hook's stdin: json.dumps of config, questions, booked, failed and summary.</summary>
    public static string HookPayload(string configPath, Report report) => PyJson.Dump(HookReport(configPath, report));

    /// <summary>What the hook is given, and [review] is built from: config, questions, booked, failed and summary.</summary>
    public static JsonObject HookReport(string configPath, Report report) => new()
    {
        ["config"] = configPath,
        ["questions"] = Report.Strings(report.Questions),
        ["booked"] = Report.Strings(report.Booked),
        ["failed"] = Report.Strings(report.Failed),
        ["summary"] = Summary(report),
    };

    /// <summary>[review]'s items for a run: a "question" for each of its questions, titled with the question.</summary>
    public static IReadOnlyList<ReviewItem> ReviewItems(JsonObject hookReport) =>
        (hookReport["questions"] as JsonArray ?? []).Select(q => new ReviewItem("question", new JsonObject { ["title"] = q?.DeepClone() })).ToList();

    /// <summary>[review]: the run's questions replace the last run's under the settings' source, so an empty list
    /// clears it (the earlier ones are settled). Logged; nothing it does stops the run.</summary>
    public static void Review(Settings settings, Report report, Action<string> log)
    {
        if (settings.Review is not { } review)
            return;
        try
        {
            var items = ReviewItems(HookReport(settings.Path, report));
            review.Open().Replace(review.Source, items);
            log($"review: {items.Count} question(s) queued under {review.Source} in {review.File}");
        }
        catch (Exception error)
        {
            log($"review queue failed: {error.Message}");
        }
    }

    /// <summary>after_run(): the settings' command, run in the settings file's folder with the report on stdin (UTF-8).
    /// Its output goes to the log; nothing it does stops the run.</summary>
    public static void AfterRun(Settings settings, Report report, Action<string> log, HookRunner? runner = null)
    {
        var payload = HookPayload(settings.Path, report);
        log($"after-run hook: {string.Join(' ', settings.AfterRun)}");
        try
        {
            var done = (runner ?? DefaultHook)(settings.AfterRun, payload, Path.GetDirectoryName(settings.Path)!);
            foreach (var line in PyStr.SplitLines(done.StandardOutput + done.StandardError))
                if (PyStr.Strip(line).Length > 0)
                    log($"  hook: {PyStr.Strip(line)}");
            if (done.ExitCode != 0)
                log($"after-run hook exited {done.ExitCode}");
        }
        catch (Exception error)
        {
            log($"after-run hook failed: {(error is Win32Exception w ? Shell.WinErrorText(w) : error.Message)}");
        }
    }

    public delegate Completed HookRunner(IReadOnlyList<string> command, string stdin, string workingDirectory);

    private static Completed DefaultHook(IReadOnlyList<string> command, string stdin, string workingDirectory) =>
        Shell.Run(command[0], command.Skip(1), TimeSpan.FromSeconds(300), stdin, workingDirectory, utf8: true);

    /// <summary>The run lock's name: calendar-ev-charger-booking-run-{key(config.path)}, win-background's key with Python's
    /// lower-casing, so a Python and a .NET run of the same settings exclude each other.</summary>
    public static string LockName(string configPath) =>
        "calendar-ev-charger-booking-run-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(PyStr.Lower(configPath))))[..16];

    /// <summary>locked_run(): one run at a time per settings file (two at once could request the same day twice), then
    /// the hook and the review queue, unless it's a dry run or approvals only.</summary>
    public static Report LockedRun(Settings settings, IOutlook outlook, Booker booker, Action<string> log, bool dryRun = false,
        bool hook = false, bool approvalsOnly = false, DateOnly? today = null, Func<DateTime>? now = null, HookRunner? runner = null,
        Pausing? pause = null)
    {
        now ??= () => DateTime.Now;
        pause ??= Pausing.Open(settings, log, now);
        Report report;
        using (Locks.Exclusive(LockName(settings.Path), 900, $"run for {settings.Path}"))
            report = Run(settings, outlook, today ?? DateOnly.FromDateTime(now()), dryRun, approvalsOnly, log, booker, now, pause);
        if (hook && !dryRun && !approvalsOnly)
        {
            if (settings.AfterRun.Count > 0)
                AfterRun(settings, report, log, runner);
            Review(settings, report, log);
        }
        return report;
    }
}
