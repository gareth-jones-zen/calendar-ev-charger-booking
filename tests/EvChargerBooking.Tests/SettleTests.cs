using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using EvChargerBooking.Parity;
using WinBackground;

namespace EvChargerBooking.Tests;

/// <summary>No test depends on when the machine running it woke: scheduled runs see no wake unless a test gives one.</summary>
internal static class NoWakeForTests
{
    [ModuleInitializer]
    internal static void Init() => Runner.SettleSource = new Settling(new FakeWakes(null), cacheFor: TimeSpan.Zero);
}

/// <summary>Wakes and the logon as a test says.</summary>
public sealed class FakeWakes(DateTime? wakeUtc) : IWakeSource
{
    public DateTime? LastWakeUtc() => wakeUtc;

    public DateTime? LogonUtc() => null;
}

/// <summary>2.6.0: a scheduled run just after a wake retries a sign-in quietly; a failure that lasts past the window is
/// counted once and notified once, with the note.</summary>
public sealed class SettleTests : IDisposable
{
    private static readonly DateTime Wake = new(2026, 11, 12, 8, 0, 0, DateTimeKind.Utc);
    private readonly Folder folder = new();
    private readonly List<string> notes = [];
    private int calls;

    public void Dispose() => folder.Dispose();

    private sealed class SignedOutGraph(Action called) : IGraph
    {
        public JsonObject Get(string url, IReadOnlyDictionary<string, string> headers)
        {
            called();
            throw new M365Graph.SignInNeededException("No usable sign-in. At a console, run: calendar-ev-charger-booking sign-in");
        }

        public JsonObject Send(string method, string url, JsonObject? body, IReadOnlyDictionary<string, string> headers) =>
            throw new InvalidOperationException("no writes");

        public void Token()
        {
            called();
            throw new M365Graph.SignInNeededException("No usable sign-in.");
        }
    }

    private int Run(DateTime wake)
    {
        var utc = Wake.AddSeconds(40);
        return EvChargerBooking.Cli.Run(["--config", folder.Settings.Path, "run", "--scheduled"], new CliHost
        {
            Out = new StringWriter(),
            Err = new StringWriter(),
            Graph = (_, _) => new SignedOutGraph(() => calls++),
            Booker = _ => (_, _) => throw new InvalidOperationException("booked"),
            Notify = (title, lines) => notes.Add(title + ": " + string.Join(" / ", lines)),
            Now = () => new DateTime(2026, 11, 12, 8, 0, 0),
            Settle = new SettleOptions
            {
                Window = TimeSpan.FromMinutes(5),
                Settling = new Settling(new FakeWakes(wake), () => utc, TimeSpan.Zero),
                Delay = (wait, _) =>
                {
                    utc += wait;
                    return Task.CompletedTask;
                },
            },
        });
    }

    [Fact]
    public void A_sign_in_failure_just_after_waking_is_retried_and_notified_once_with_the_note()
    {
        Assert.Equal(1, Run(Wake));
        Assert.True(calls > 2);
        var note = Assert.Single(notes);
        Assert.StartsWith("calendar-ev-charger-booking needs a sign-in: ", note, StringComparison.Ordinal);
        Assert.EndsWith(" (also failing since " + Wake.AddSeconds(40).ToLocalTime().ToString("HH:mm") + ", just after waking)", note, StringComparison.Ordinal);
        Assert.Contains("settle: held, not notified: run failed 40 s after waking", File.ReadAllText(Path.Combine(folder.Path, "log_file")), StringComparison.Ordinal);
    }

    [Fact]
    public void Outside_the_window_it_notifies_at_once()
    {
        Assert.Equal(1, Run(Wake.AddMinutes(-20)));
        Assert.Equal(1, calls);
        Assert.DoesNotContain("also failing", Assert.Single(notes), StringComparison.Ordinal);
    }

    [Fact]
    public void Settle_minutes_is_a_known_setting() => Assert.Contains("settle_minutes", Settings.KnownKeys);
}
