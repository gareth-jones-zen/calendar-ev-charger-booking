using BackgroundTools.WriteDoor;
using WinBackground;
using LibDoor = BackgroundTools.WriteDoor.WriteDoor;

namespace EvChargerBooking;

/// <summary>
/// The pause gate (background-tools-lib's WriteDoor), asked before every write in the owner's name: each form
/// submission (a run's, <see cref="Actor.Auto"/>; <c>book --submit</c>'s, <see cref="Actor.Hand"/>) and each travel
/// block renamed for an approval (a run's, or <c>approvals</c>', both <see cref="Actor.Auto"/>). It reads
/// <c>pause_file</c> afresh each time; with none, nothing is ever paused. Dry runs and a <c>book</c> preview send
/// nothing, so they're never asked.
/// <para><b>Re-derived, not replayed:</b> a submission held isn't recorded in the state file, so the first run after the
/// pause books each day still ahead that asks for one (a day gone by never is); a rename held is made by the first run
/// after the pause that still finds the block needing it. No review item: nothing is lost.</para>
/// <para>No outbound guard: the outbound-guard design gives this tool none (the form takes a date and a start time).</para>
/// </summary>
public sealed class Pausing
{
    public const string Submission = "charger request";
    public const string Rename = "travel block rename";

    private readonly LibDoor door;
    private readonly Func<DateTimeOffset> clock;
    private readonly string? path;

    private Pausing(LibDoor door, Func<DateTimeOffset> clock, string? path)
    {
        this.door = door;
        this.clock = clock;
        this.path = path;
    }

    /// <summary>What this version honours, for right-hand's manifest and <c>pause status</c>.</summary>
    public static readonly IReadOnlyList<string> Capabilities = [Pause.Capability];

    public static Pausing Open(Settings settings, Action<string> log, Func<DateTime>? now = null)
    {
        Func<DateTimeOffset> clock = () => new DateTimeOffset((now ?? (() => DateTime.Now))());
        return new Pausing(LibDoor.Open(new DoorOptions { Tool = Cli.Prog, PauseFile = settings.PauseFile, Log = log, Clock = clock }), clock,
            settings.PauseFile);
    }

    /// <summary>An unattended write about to be made: true when it's held (the door logs it, with the pause).</summary>
    public bool Holds(string what) => !door.Check(Actor.Auto, what).Go;

    /// <summary>A submission by hand (<c>book --submit</c>): the door's pass, to refuse (exit 2) or say and go.</summary>
    public DoorPass ByHand(string what) => door.Check(Actor.Hand, what);

    /// <summary>The pause in force over this tool now, for a preview's line (null when none).</summary>
    public PauseGate Gate() => Pause.Read(path).For(Cli.Prog, clock());

    public DateTimeOffset Now() => clock();
}
