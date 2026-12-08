using System.Text.Json.Nodes;
using EvChargerBooking.Parity;

namespace EvChargerBooking.Tests;

/// <summary>2.7.1: the approval is written into the travel block that caused the booking (the day's first), whenever
/// it starts; recorded in the state when it's booked; if it has moved or gone, the day's first travel block; with none,
/// a question. A later block that day is never touched, and morning_before is ignored.</summary>
public sealed class RenameBlockTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 11, 12);   // a Thursday; Mon 16 Nov is in the window
    private const string Day = "2026-11-16";
    private readonly Folder folder = new();
    private Settings Config => folder.Settings;

    public RenameBlockTests()
    {
        Config.StartTime = "";   // no fixed start: the slot starts when the first block ends
        Config.Approvals.MorningBefore = 12;   // as GJ's settings have it: ignored now
    }

    public void Dispose() => folder.Dispose();

    private static JsonObject Block(string from, string to, string subject = "Travel; EV", string? id = null) => new()
    {
        ["id"] = id ?? $"{Day}-{from}", ["subject"] = subject, ["isAllDay"] = false,
        ["start"] = new JsonObject { ["dateTime"] = $"{Day}T{from}:00.0000000", ["timeZone"] = "GMT Standard Time" },
        ["end"] = new JsonObject { ["dateTime"] = $"{Day}T{to}:00.0000000", ["timeZone"] = "GMT Standard Time" },
    };

    /// <summary>A run that books Mon 16 Nov from these blocks (no approvals yet); the start it asked for.</summary>
    private string Book(params JsonObject[] events)
    {
        var booked = new List<SlotStart>();
        var report = Runner.Run(Config, new FakeOutlook([PythonTests.Segment(Day, "office")], events, []), Today, false, false, folder.Log,
            (_, _, start) =>
            {
                booked.Add(start);
                return $"Submitted: {start.Time}.";
            }, () => new DateTime(2026, 11, 12, 8, 0, 0));
        Assert.Equal([Day], report.Booked);
        return Assert.Single(booked).Time;
    }

    /// <summary>Facilities' approval arrives, and the calendar is now these blocks: what was renamed, and the questions.</summary>
    private (JsonArray Renamed, List<string> Questions) Approve(string start, params JsonObject[] events)
    {
        var outlook = new FakeOutlook([], events, [PythonTests.Reply(Day, start: start)]);
        var questions = Runner.ApplyApprovals(Config, outlook, Today, false, folder.Log);
        return (outlook.Renamed, questions);
    }

    private JsonObject Recorded() => (JsonObject)((JsonObject)State.Load(Config.StateFile)[Day]!)["block"]!;

    private static string Renamed(string start, string end) => $"Travel; EV – Charger 1 (Rear), {start}–{end}";

    [Fact]
    public void A_13_00_arrival_block_is_renamed()
    {
        var arrival = Block("13:00", "13:30");
        Assert.Equal("13:30", Book(arrival));
        Assert.Equal("""{"end":"2026-11-16T13:30","id":"2026-11-16-13:00","start":"2026-11-16T13:00"}""", Recorded().ToJsonString());
        var (renamed, questions) = Approve("13:30", arrival);
        var only = Assert.Single(renamed)!.AsArray();
        Assert.Equal(["2026-11-16-13:00", Renamed("13:30", "17:30"), "Charger 1 (Rear)"], only.Select(n => (string)n!));
        Assert.Empty(questions);
        Assert.Contains($"updated Mon 16 Nov Travel block -> {Renamed("13:30", "17:30")}", folder.Lines);
    }

    [Fact]
    public void A_morning_block_is_renamed_as_before()
    {
        var morning = Block("07:00", "08:00");
        Assert.Equal("08:00", Book(morning));
        var (renamed, questions) = Approve("08:00", morning);
        Assert.Equal("2026-11-16-07:00", (string)renamed.Single()![0]!);
        Assert.Equal(Renamed("08:00", "12:00"), (string)renamed.Single()![1]!);
        Assert.Empty(questions);
    }

    [Theory]
    [InlineData("07:00", "08:00")]
    [InlineData("13:00", "13:30")]
    public void With_two_travel_blocks_only_the_first_is_renamed(string from, string to)
    {
        // The journey home says EV; the first block gives the start and is the one written into.
        JsonObject[] blocks = [Block("17:30", "18:30", "Travel; EV"), Block(from, to, "Travel")];
        Book(blocks);
        Assert.Equal($"{Day}-{from}", (string)Recorded()["id"]!);
        var (renamed, _) = Approve(to, blocks);
        Assert.Equal($"{Day}-{from}", (string)renamed.Single()![0]!);
        Assert.DoesNotContain(renamed, r => (string)r![0]! == $"{Day}-17:30");
    }

    [Fact]
    public void The_recorded_block_moved_falls_back_to_the_days_first()
    {
        Book(Block("13:00", "13:30"));
        // Since booking: the 13:00 block was moved to 14:00, and there's a journey home.
        var (renamed, questions) = Approve("13:30", Block("14:00", "14:30", id: $"{Day}-13:00"), Block("17:30", "18:30", "Travel"));
        Assert.Equal($"{Day}-13:00", (string)renamed.Single()![0]!);
        Assert.Empty(questions);
        Assert.Contains("Mon 16 Nov: the Travel block that asked for the slot has moved or gone; the day's first (14:00–14:30) is updated instead", folder.Lines);
    }

    [Fact]
    public void The_recorded_block_gone_falls_back_to_the_days_first()
    {
        Book(Block("13:00", "13:30"));
        var (renamed, questions) = Approve("13:30", Block("12:00", "12:45", "Travel", id: "another"));
        Assert.Equal("another", (string)renamed.Single()![0]!);
        Assert.Empty(questions);
    }

    [Fact]
    public void The_recorded_block_gone_with_no_other_renames_nothing_and_asks()
    {
        Book(Block("13:00", "13:30"));
        var (renamed, questions) = Approve("13:30", Block("09:00", "10:00", "Standup", id: "standup"));
        Assert.Empty(renamed);
        Assert.Equal(["Mon 16 Nov: EV approved (Charger 1 (Rear)), but the Travel block that asked for it has gone and there's no other "
                      + "Travel block that day, so the calendar wasn't updated. If you're still going in, put the block back; if not, "
                      + "cancel the slot with Facilities."], questions);
        // The approval itself is still recorded.
        Assert.Equal("Charger 1 (Rear)", (string)((JsonObject)State.Load(Config.StateFile)[Day]!)["approved"]!);
    }

    [Fact]
    public void A_day_booked_before_2_7_1_goes_into_the_days_first_block_or_is_only_logged()
    {
        State.Save(Config.StateFile, new JsonObject { [Day] = new JsonObject { ["start"] = "08:00", ["submitted"] = "2026-11-10T08:00:00" } });
        var (renamed, questions) = Approve("13:30", Block("17:30", "18:30", "Travel"), Block("13:00", "13:30"));
        Assert.Equal($"{Day}-13:00", (string)renamed.Single()![0]!);
        Assert.Empty(questions);

        State.Save(Config.StateFile, new JsonObject { [Day] = new JsonObject { ["start"] = "08:00", ["submitted"] = "2026-11-10T08:00:00" } });
        (renamed, questions) = Approve("13:30");
        Assert.Empty(renamed);
        Assert.Empty(questions);
        Assert.Contains("Mon 16 Nov: EV approved (Charger 1 (Rear)) but no Travel block that day to update (not raised)", folder.Lines);
    }

    [Fact]
    public void With_a_fixed_start_the_days_first_block_is_recorded_and_renamed()
    {
        Config.StartTime = "08:00";
        // The calendar is read without ends when the start is fixed.
        var arrival = Block("13:00", "13:30");
        arrival.Remove("end");
        arrival.Remove("isAllDay");
        Assert.Equal("08:00", Book(Block("17:30", "18:30", "Travel"), arrival));
        Assert.Equal("""{"id":"2026-11-16-13:00","start":"2026-11-16T13:00"}""", Recorded().ToJsonString());
        var (renamed, _) = Approve("08:00", Block("17:30", "18:30", "Travel"), arrival);
        Assert.Equal($"{Day}-13:00", (string)renamed.Single()![0]!);
    }

    [Fact]
    public void Morning_before_is_still_accepted_and_ignored()
    {
        // Settings that still set it load (the template's last section is [approvals]).
        var settings = Settings.Parse(File.ReadAllText(Config.Path) + "morning_before = 9\n", Config.Path);
        Assert.Equal(9, settings.Approvals.MorningBefore);
        Config.Approvals.MorningBefore = 9;   // a 10:00 block would have been left alone before 2.7.1
        Book(Block("10:00", "10:30"));
        var (renamed, _) = Approve("10:30", Block("10:00", "10:30"));
        Assert.Equal($"{Day}-10:00", (string)renamed.Single()![0]!);
    }
}
