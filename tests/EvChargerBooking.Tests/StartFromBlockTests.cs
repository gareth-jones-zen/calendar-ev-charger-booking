using System.Text.Json.Nodes;
using EvChargerBooking.Parity;
using PyCompat;
using ReviewQueue;

namespace EvChargerBooking.Tests;

/// <summary>2.7.0: with no fixed start_time, the slot starts when the day's first travel block ends (rounded up to
/// the form's next start time); a fixed start_time overrides it.</summary>
public sealed class StartFromBlockTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 11, 12);   // a Thursday; Mon 16 Nov is in the window
    private readonly Folder folder = new();
    private Settings Config => folder.Settings;

    public StartFromBlockTests()
    {
        Config.StartTime = "";   // the new default: no fixed start
        Config.Approvals.Enabled = false;
    }

    public void Dispose() => folder.Dispose();

    private static JsonObject Block(string day, string from, string to, string subject = "Travel; EV", string zone = "GMT Standard Time",
        bool allDay = false, string? toDay = null) => new()
    {
        ["id"] = $"{day}-{from}", ["subject"] = subject, ["isAllDay"] = allDay,
        ["start"] = new JsonObject { ["dateTime"] = $"{day}T{from}:00.0000000", ["timeZone"] = zone },
        ["end"] = new JsonObject { ["dateTime"] = $"{toDay ?? day}T{to}:00.0000000", ["timeZone"] = zone },
    };

    private static FakeOutlook Outlook(string day, params JsonObject[] events) =>
        new([PythonTests.Segment(day, "office")], events, []);

    private (Report Report, List<SlotStart> Booked) Run(FakeOutlook outlook, DateOnly? today = null, bool dryRun = false)
    {
        var booked = new List<SlotStart>();
        var report = Runner.Run(Config, outlook, today ?? Today, dryRun, false, folder.Log, (_, _, start) =>
        {
            booked.Add(start);
            return $"Submitted: {start.Time}.";
        }, () => new DateTime(2026, 11, 12, 8, 0, 0));
        return (report, booked);
    }

    [Theory]
    [InlineData("07:00", "08:00", "08:00")]
    [InlineData("11:00", "12:00", "12:00")]
    public void The_start_is_when_the_travel_block_ends(string from, string to, string start)
    {
        var (report, booked) = Run(Outlook("2026-11-16", Block("2026-11-16", from, to)));
        Assert.Equal(["2026-11-16"], report.Booked);
        Assert.Equal(new SlotStart(start, $"from the Travel block ending {to}", true), Assert.Single(booked));
        var saved = (JsonObject)State.Load(Config.StateFile)["2026-11-16"]!;
        Assert.Equal(start, (string)saved["start"]!);
        Assert.Equal($"from the Travel block ending {to}", (string)saved["start_from"]!);
        Assert.Contains($"book Mon 16 Nov at {start} (from the Travel block ending {to})", folder.Lines);
    }

    [Fact]
    public void The_first_travel_block_of_the_day_gives_the_start_and_ev_in_any_of_them_books()
    {
        // Listed out of order; the evening one says EV, the morning one is the first.
        var (report, booked) = Run(Outlook("2026-11-16",
            Block("2026-11-16", "17:00", "18:00", "Travel; EV"), Block("2026-11-16", "07:00", "08:00", "Travel"),
            Block("2026-11-16", "06:00", "06:30", "Gym")));
        Assert.Equal(["2026-11-16"], report.Booked);
        Assert.Equal("08:00", Assert.Single(booked).Time);
    }

    [Fact]
    public void An_end_between_the_forms_times_is_rounded_up()
    {
        Config.Form.StartChoices = ["07:00", "07:30", "08:00", "08:30"];
        var (_, booked) = Run(Outlook("2026-11-16", Block("2026-11-16", "07:00", "07:45")));
        Assert.Equal(new SlotStart("08:00", "from the Travel block ending 07:45, rounded up to the form's next start time", true), Assert.Single(booked));
        Assert.Equal("08:00", Planner.RoundUp("07:45", ["08:30", "08:00", "07:30"]));   // whatever the order
        Assert.Equal("07:30", Planner.RoundUp("07:30", ["07:00", "07:30"]));             // a time on the form is kept
    }

    [Fact]
    public void An_end_after_the_last_time_books_nothing_and_raises_an_item()
    {
        Config.Form.StartChoices = ["07:00", "08:00", "16:00"];
        Config.Review = new ReviewSettings(Path.Combine(folder.Path, "pending.json"), "ev", "ev-start-test-" + Guid.NewGuid().ToString("N"));
        var booked = new List<SlotStart>();
        var report = Runner.LockedRun(Config, Outlook("2026-11-16", Block("2026-11-16", "16:30", "17:30")), (_, _, s) =>
        {
            booked.Add(s);
            return "Submitted";
        }, folder.Log, hook: true, today: Today, now: () => new DateTime(2026, 11, 12, 8, 0, 0));
        const string question = "Mon 16 Nov: Travel block says EV but the day's first Travel block ends at 17:30, after the form's "
                                + "last start time (16:00): not booked (book it by hand with --start).";
        Assert.Empty(booked);
        Assert.Empty(report.Booked);
        Assert.Equal([question], report.Questions);
        Assert.Equal([question], Config.Review.Open().Items("ev").Select(i => (string)i["title"]!));
        Assert.Empty(State.Load(Config.StateFile));
    }

    [Theory]
    [InlineData(true, null, "is all day, so there's no time to start the slot from")]
    [InlineData(false, "2026-11-17", "ends on another day, so there's no time to start the slot from")]
    public void An_all_day_block_or_one_with_no_usable_end_books_nothing_and_asks(bool allDay, string? toDay, string why)
    {
        var block = allDay ? Block("2026-11-16", "00:00", "00:00", allDay: true, toDay: "2026-11-17") : Block("2026-11-16", "22:00", "01:00", toDay: toDay);
        var (report, booked) = Run(Outlook("2026-11-16", block));
        Assert.Empty(booked);
        Assert.Equal([$"Mon 16 Nov: Travel block says EV but the day's first Travel block {why}: not booked (book it by hand with --start)."],
            report.Questions);
        var noEnd = Block("2026-11-16", "07:00", "08:00");
        noEnd.Remove("end");
        Assert.Equal(new FirstBlock(null, "has no end time that can be read"), Planner.FirstBlocks(Config, [noEnd])[new DateOnly(2026, 11, 16)]);
    }

    [Fact]
    public void A_start_time_in_the_settings_overrides_the_block()
    {
        Config.StartTime = "09:00";
        var (report, booked) = Run(Outlook("2026-11-16", Block("2026-11-16", "11:00", "12:00")));
        Assert.Equal(["2026-11-16"], report.Booked);
        Assert.Equal(new SlotStart("09:00", "from settings", false), Assert.Single(booked));
        Assert.False(((JsonObject)State.Load(Config.StateFile)["2026-11-16"]!).ContainsKey("start_from"));
        Assert.Equal("Start: 09:00 every day (from settings).", Runner.StartRule(Config));
        // ...and the calendar is read as it always was, without the entries' ends.
        Assert.Equal(EvChargerBooking.Outlook.EventsUrl(Today, Today.AddDays(1)), EventsUrlFor(Config));
    }

    [Theory]
    [InlineData("2026-07-14", "06:00", "07:00", "08:00")]   // BST: 07:00 UTC is 08:00 in London
    [InlineData("2026-12-08", "07:00", "08:00", "08:00")]   // GMT: 08:00 UTC is 08:00 in London
    [InlineData("2026-03-30", "09:00", "10:30", "11:30")]   // the Monday after the clocks went forward
    [InlineData("2026-10-26", "09:00", "10:30", "10:30")]   // the Monday after they went back
    public void A_time_graph_gives_in_utc_is_converted_to_local_time(string day, string from, string to, string start)
    {
        var date = Planner.FromIsoDate(day);
        var (report, booked) = Run(Outlook(day, Block(day, from, to, zone: "UTC")), today: date.AddDays(-1));
        Assert.Equal([day], report.Booked);
        Assert.Equal(start, Assert.Single(booked).Time);
        // In the settings' own zone (what Graph is asked for), the time is as given.
        Assert.Equal(new DateTime(2026, 7, 14, 6, 0, 0),
            Planner.LocalTime(new JsonObject { ["dateTime"] = "2026-07-14T06:00:00.0000000", ["timeZone"] = "GMT Standard Time" }, "GMT Standard Time"));
    }

    [Fact]
    public void The_dry_run_says_the_start_and_why_and_books_nothing()
    {
        var (report, booked) = Run(Outlook("2026-11-16", Block("2026-11-16", "11:00", "12:00")), dryRun: true);
        Assert.Empty(booked);
        Assert.Contains("would book Mon 16 Nov at 12:00 (from the Travel block ending 12:00)", folder.Lines);
        Assert.Equal("Start: when the day's first Travel block ends, rounded up to the form's next start time when it's filled in.",
            Runner.StartRule(Config));
        Assert.Empty(report.Booked);
    }

    [Fact]
    public void Status_says_where_a_start_came_from_and_how_new_ones_are_chosen()
    {
        State.Save(Config.StateFile, new JsonObject
        {
            ["2026-11-16"] = new JsonObject { ["start"] = "12:00", ["start_from"] = "from the Travel block ending 12:00", ["submitted"] = "2026-11-12T08:00:00" },
            ["2026-11-17"] = new JsonObject { ["start"] = "08:00", ["submitted"] = "2026-11-12T08:00:00" },
        });
        var output = new StringWriter();
        Cli.Status(Config, new CliHost { Out = output, Now = () => new DateTime(2026, 11, 12, 9, 0, 0) }, rule: true);
        Assert.Equal("Mon 16 Nov  12:00  awaiting approval  (from the Travel block ending 12:00)\n"
                     + "Tue 17 Nov  08:00  awaiting approval\n"
                     + "Start: when the day's first Travel block ends, rounded up to the form's next start time when it's filled in.\n",
            output.ToString().Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_a_fixed_start_the_calendar_read_asks_for_each_entrys_end()
    {
        Assert.Contains("%24select=id%2Csubject%2Cstart%2Cend%2CisAllDay%2Clocation", EventsUrlFor(Config), StringComparison.Ordinal);
    }

    [Fact]
    public void Start_choices_must_be_times()
    {
        var path = Path.Combine(folder.Path, "choices.toml");
        Assert.Equal(["07:00", "16:00"], Settings.Parse("[form]\nstart_choices = [\"07:00\", \"16:00\"]\n", path).Form.StartChoices);
        Assert.Empty(Settings.Parse("[form]\n", path).Form.StartChoices);
        Assert.Contains("should be a time such as", Assert.Throws<PyValueError>(() => Settings.Parse("[form]\nstart_choices = [\"8am\"]\n", path)).Message);
        Assert.Contains("should be a list of times", Assert.Throws<PyValueError>(() => Settings.Parse("[form]\nstart_choices = \"08:00\"\n", path)).Message);
    }

    /// <summary>The calendar URL the real Outlook class reads with these settings.</summary>
    private static string EventsUrlFor(Settings settings)
    {
        var graph = new UrlGraph();
        new EvChargerBooking.Outlook(settings, graph, WriteDoor.Refusing()).Events(Today, Today.AddDays(1));
        return Assert.Single(graph.Urls);
    }

    private sealed class UrlGraph : IGraph
    {
        public List<string> Urls { get; } = [];

        public JsonObject Get(string url, IReadOnlyDictionary<string, string> headers)
        {
            Urls.Add(url);
            return new JsonObject { ["value"] = new JsonArray() };
        }

        public JsonObject Send(string method, string url, JsonObject? body, IReadOnlyDictionary<string, string> headers) =>
            throw new InvalidOperationException("no writes");

        public void Token()
        {
        }
    }
}
