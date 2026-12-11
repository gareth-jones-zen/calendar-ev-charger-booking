using System.Text.Json.Nodes;
using EvChargerBooking.Parity;
using WinBackground;

namespace EvChargerBooking.Tests;

/// <summary>2.8.0: the pause gate (background-tools-lib's WriteDoor, through Pausing) before every submission and
/// rename. A run's are unattended: held, nothing recorded, and the first run after the pause books the days still ahead
/// and renames what still needs it. `book --submit` is by hand: a soft pause lets it go, a hard one refuses it (exit 2).
/// Everything here is made up.</summary>
public sealed class PauseTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 11, 12);   // a Thursday
    private static readonly DateTime Now = new(2026, 11, 12, 8, 0, 0);
    private readonly Folder folder = new();
    private Settings Config => folder.Settings;
    private string PausePath => Path.Combine(folder.Path, "pause.json");

    public PauseTests()
    {
        Config.PauseFile = PausePath;
        // The command line loads the settings file: the pause file at the top, and the tests' state and car files.
        var text = File.ReadAllText(Config.Path)
            .Replace(Path.Combine(folder.Path, "state_file"), Config.StateFile, StringComparison.Ordinal)
            .Replace(Path.Combine(folder.Path, "car_file"), Config.CarFile, StringComparison.Ordinal);
        File.WriteAllText(Config.Path, $"pause_file = '{PausePath}'\n" + text);
    }

    public void Dispose() => folder.Dispose();

    private void Pause(string scope = "all", bool hard = false) =>
        File.WriteAllBytes(PausePath, PauseState.Empty.With(scope, new DateTimeOffset(Now.AddHours(-1)), null, "Kestrel week", hard).ToBytes());

    private static FakeOutlook Outlook() => new(
        [PythonTests.Segment("2026-11-16", "office"), PythonTests.Segment("2026-11-24", "office")],
        [PythonTests.Event("2026-11-16", "Travel; EV"), PythonTests.Event("2026-11-24", "Travel; EV", 7, "tue-morning")],
        [PythonTests.Reply("2026-11-24")]);

    private (Report Report, List<DateOnly> Submitted) Run(FakeOutlook outlook, bool dryRun = false)
    {
        var submitted = new List<DateOnly>();
        var report = Runner.LockedRun(Config, outlook, (_, day, _) =>
        {
            submitted.Add(day);
            return "Submitted: 08:00.";
        }, folder.Log, dryRun: dryRun, today: Today, now: () => Now);
        return (report, submitted);
    }

    [Fact]
    public void Paused_a_run_submits_and_renames_nothing_records_nothing_and_after_the_pause_does_both()
    {
        File.WriteAllText(Config.StateFile, """{"2026-11-24": {"start": "08:00"}}""");   // asked for earlier: its approval has come
        Pause();
        var outlook = Outlook();
        var (report, submitted) = Run(outlook);
        Assert.Empty(submitted);
        Assert.Empty(outlook.Renamed);
        Assert.Equal(["2026-11-16"], report.Held);
        Assert.Equal(1, report.HeldRenames);
        Assert.Empty(report.Failed);
        Assert.Empty(report.Questions);
        Assert.False(State.Load(Config.StateFile).ContainsKey("2026-11-16"));
        Assert.Equal("0 booked, 0 failed, 0 question(s); paused: would book 1, rename 1, nothing sent", Runner.Summary(report));
        Assert.Equal("""{"booked":["2026-11-16"],"renames":1}""", report.ToJson()["held"]!.ToJsonString());
        Assert.Contains("charger request: held, nothing sent (paused (all) since 07:00, until resumed: Kestrel week; by auto)", folder.Lines);
        Assert.Contains("travel block rename: held, nothing sent (paused (all) since 07:00, until resumed: Kestrel week; by auto)", folder.Lines);
        Assert.Contains("book Mon 16 Nov: held while paused (nothing submitted)", folder.Lines);

        File.Delete(PausePath);
        outlook = Outlook();
        (report, submitted) = Run(outlook);
        Assert.Equal([new DateOnly(2026, 11, 16)], submitted);
        Assert.Single(outlook.Renamed);
        Assert.Empty(report.Held);
        Assert.Null(report.ToJson()["held"]);
        Assert.DoesNotContain("paused", Runner.Summary(report));
    }

    [Fact]
    public void Another_tools_pause_holds_nothing_and_a_dry_run_isnt_asked()
    {
        Pause("calendar-cover-rota");
        var (report, submitted) = Run(Outlook());
        Assert.Equal(2, submitted.Count);   // both office days asking for a slot

        Pause();
        folder.Lines.Clear();
        File.Delete(Config.StateFile);
        (report, submitted) = Run(Outlook(), dryRun: true);
        Assert.Empty(submitted);
        Assert.Empty(report.Held);
        Assert.DoesNotContain(folder.Lines, l => l.Contains("held", StringComparison.Ordinal));
    }

    [Fact]
    public void A_pause_file_that_wont_read_holds_a_run()
    {
        File.WriteAllText(PausePath, "[]");
        var outlook = Outlook();
        var (report, submitted) = Run(outlook);
        Assert.Empty(submitted);
        Assert.Equal(["2026-11-16", "2026-11-24"], report.Held);
        Assert.Contains(folder.Lines, l => l.StartsWith("charger request: held, nothing sent (the pause file can't be read", StringComparison.Ordinal));
    }

    private (int Code, string Out, string Err, List<bool> Forms) Book(params string[] argv)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var forms = new List<bool>();
        var code = EvChargerBooking.Cli.Run(["--config", Config.Path, "book", "2026-11-16", "--start", "08:00", .. argv], new CliHost
        {
            Out = output,
            Err = error,
            BookForm = (_, _, door, submit, _, _, _) =>
            {
                forms.Add(submit);
                return submit ? "Submitted: 08:00." : "Preview: screenshot taken.";
            },
            Now = () => Now,
        });
        return (code, output.ToString(), error.ToString(), forms);
    }

    [Fact]
    public void Book_submit_goes_through_a_soft_pause_and_a_hard_one_or_a_broken_file_refuses_it()
    {
        Pause(hard: true);
        var (code, output, error, forms) = Book();
        Assert.Equal(0, code);
        Assert.Contains("paused hard (all) since 07:00, until resumed: Kestrel week: --submit is refused while it lasts.", output);
        Assert.Equal([false], forms);

        (code, output, error, forms) = Book("--submit");
        Assert.Equal(2, code);
        Assert.Empty(forms);
        Assert.Contains("Paused hard (all) since 07:00, until resumed: Kestrel week: held, nothing sent. `right-hand resume` first.", error);
        Assert.False(File.Exists(Config.StateFile) && State.Load(Config.StateFile).ContainsKey("2026-11-16"));

        File.WriteAllText(PausePath, "{\"version\": 1, \"all\": {\"since\": \"no time\"}}");
        (code, _, error, forms) = Book("--submit");
        Assert.Equal(2, code);
        Assert.Empty(forms);
        Assert.Contains("`right-hand resume` rewrites it.", error);

        Pause();
        (code, output, _, forms) = Book("--submit");
        Assert.Equal(0, code);
        Assert.Equal([true], forms);
        Assert.Contains("Paused (all) since 07:00, until resumed: Kestrel week: this goes because you ran it by hand.", output);
        Assert.True(State.Load(Config.StateFile).ContainsKey("2026-11-16"));
    }

    [Fact]
    public void Pause_file_comes_from_the_base_and_capabilities_says_pause()
    {
        File.WriteAllText(Path.Combine(folder.Path, "base-config.toml"), $"pause_file = '{PausePath}'\norg_domains = [\"example.com\"]\n");
        var own = Path.Combine(folder.Path, "own.toml");
        File.WriteAllText(own, "base = \"base-config.toml\"\n" + File.ReadAllText(Config.Path).Replace($"pause_file = '{PausePath}'\n", "", StringComparison.Ordinal));
        Assert.Equal(PausePath, Settings.Load(own, Settings.Environment).PauseFile);

        var output = new StringWriter();
        Assert.Equal(0, EvChargerBooking.Cli.Run(["capabilities"], new CliHost { Out = output, Err = output }));
        Assert.Equal("pause\n", output.ToString().ReplaceLineEndings("\n"));
    }
}
