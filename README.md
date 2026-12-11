# calendar-ev-charger-booking

Books an office EV charging slot for you when your Outlook calendar asks for one, and puts the charge point you're given into your calendar.

It's for workplaces where charging slots are requested through a **Microsoft Form**, and approved by someone who emails back. Every 15 minutes in working hours it:

1. **Looks ahead** (14 days by default) for calendar entries that ask for a slot. The usual habit is a "Travel" block on each office day, with "EV" in it when you want the charger: `Travel; EV`.
2. **Checks Outlook's "My work plan"** says you're in the office that day (optional).
3. **Submits the form** for each such day, once, starting when that day's first travel block ends (or at a fixed time you set).
4. **Reads the approval emails** and renames the travel block that asked for the slot with the charge point you were given: `Travel; EV – Charger 1 (Rear), 08:00–12:00`, with the charger as the location.
5. **Asks you** about anything it can't decide (below), with a Windows notification.

**It never cancels anything.** Cancelling means contacting whoever runs the chargers, so that's left to you. A day you've requested that's no longer an office day is logged, not raised.

## What it decides

For each day from tomorrow (weekdays only by default):

| Work plan | Calendar entry | Already requested? | What it does |
|---|---|---|---|
| Office | Asks for a slot | No | **Books it** |
| Not office | Asks for a slot | No | **Asks you**, and doesn't book |
| Office | Doesn't ask (a plain "Travel"), or none | No | Nothing (logged) |
| Not office | Anything | Yes | Logged only: never raised, never cancelled |

With `work_plan = ""` the work plan isn't read, and every day whose entry asks is booked.

**It also asks you when:** a booking fails; a request is declined; the next working day's request still isn't approved; the day's travel block gives no start it can use (below); or Microsoft didn't confirm a rename (below, under Notifications).

**A submission is a request, not a booking.** Someone approves it, and the approval email is what puts the charge point in your calendar.

## The start time

**The slot starts when the day's first travel block ends** (2.7.0): a block from 07:00 to 08:00 asks for 08:00; one from
11:00 to 12:00 asks for 12:00.

- **The first block** is the earliest-starting entry that day matching `[trigger] entry`, whether or not it's the one
  that says "EV": as before, "EV" in any of the day's travel blocks asks for a slot, and the first block says when.
- **Times are your local time** (`timezone`), summer time included: the calendar is read in that zone, and a time
  Microsoft gives in another (UTC, say) is converted.
- **Rounded up to the form's start times.** If the block's end isn't one of the start question's choices, the first
  choice after it is asked for (07:45 becomes 08:00 when the times are every half hour). The choices come from
  `[form] start_choices` if you list them, so a run knows the start before it opens the form; and the form's own list
  is read when it's filled in, so a change there is still followed.
- **Not booked, and asked about instead, when** the first block ends after the form's last start time, is all day,
  ends on another day, or has no end time that can be read. Book such a day by hand with `book <date> --submit
  --start 09:00`.
- **A fixed start overrides all of this:** `[booking] start_time = "08:00"` asks for 08:00 every day, exactly as
  given (it must be one of the form's choices), and the calendar is read without the entries' end times, as before
  2.7.0. A `start_time` in the car's details does the same when the settings don't set one.

`run --dry-run` starts with how the start is chosen (`Start: 08:00 every day (from settings).`) and says each day's
start from a block: `would book Mon 14 Dec at 12:00 (from the Travel block ending 12:00)`. `status` shows where each
request's start came from and, last, how new ones are chosen. `book <date>` without `--start` uses the fixed start or,
without one, that day's first travel block (a read of the calendar).

The rename still takes the start from the approval email, so it says what was actually approved.

## Which block the approval goes into

**The travel block that caused the booking, whenever it starts** (2.7.1): the day's first travel block, the same one
whose end gave the start, so a 13:00 arrival block is renamed just as a 07:00 one is. With a fixed start it's still the
day's first travel block.

- **It's recorded when the day is booked** (its event id, start and end, as `block` in the state file), and the
  approval is written into that block when it arrives.
- **If that block has moved or gone**, the day's first travel block is renamed instead (the log says so). If there's
  no travel block that day at all, nothing is renamed and you're asked (a question, so a review item): nothing else is
  guessed at.
- **A later travel block that day (the journey home) is never renamed.**
- A day booked before 2.7.1 (nothing recorded) goes into the day's first travel block; with none, it's logged as
  before, not raised.
- `[approvals] morning_before` is no longer used: it's still accepted, so existing settings load, and ignored.

## Install

Windows (x64) with Microsoft Edge, which Windows has; nothing else.

1. Download `calendar-ev-charger-booking-<version>-win-x64.zip` from [Releases](https://github.com/gareth-jones-zen/calendar-ev-charger-booking/releases).
2. Unzip it to a folder that will stay put, such as `%LOCALAPPDATA%\Programs\calendar-ev-charger-booking`. The scheduled task (`autostart`) runs the program from there.
3. Run the commands below from that folder, or add it to your `PATH`.

It holds two programs: `calendar-ev-charger-booking.exe`, for a console, and `calendar-ev-charger-booking-background.exe`, the same program with no
window, which the scheduled task runs. It drives your installed Edge directly, so there's no browser to download.

### Upgrading from ev-charger-booking

The tool was called `ev-charger-booking` until 2.3.0. **It knows which days it has already requested only from its state
file** (one entry per date), so the state must move with it, or it could request a day twice. To move an install:
`ev-charger-booking autostart off`; unzip 2.3.0 to `%LOCALAPPDATA%\Programs\calendar-ev-charger-booking`; move the
state file and the `.notified.json` beside it (its name follows the state file's), or point `state_file` at the old
one; then `calendar-ev-charger-booking run --dry-run`, which should book nothing already requested;
`calendar-ev-charger-booking autostart on`, and delete the old folder. With no `state_file` set, the default folder is
now `%LOCALAPPDATA%\calendar-ev-charger-booking` (state, log, car file, Edge profile, screenshots): move it too. The
review queue's `source` is a setting, so it doesn't change.

## Getting started

```
calendar-ev-charger-booking config     # create the settings file and say where it is
```

**1. Fill in the settings file** (below). The parts specific to your workplace are the form's address and questions, and who sends the approvals. If a colleague already uses it, copy their `[form]` and `[approvals]` sections.

**2. Add your car's details**, in the settings (1.2.0):

```toml
[car]
make = "Make"                 # the form's {car_make}
model = "Model"               # {car_model}
registration = "YOUR REG"     # {car_registration}
additional_information = ""   # any other key is used as it's named
```

Or keep them in a file of their own, `car_file` (default `%LOCALAPPDATA%\calendar-ev-charger-booking\car.json`), if your settings file is somewhere shared:

```json
{"car_make": "Make", "car_model": "Model", "car_registration": "YOUR REG", "additional_information": ""}
```

`[car]`, when it's there, wins. Any key can be used in the form's fields, and `start_time` is used as a fixed start if `[booking]` doesn't set one. The file must be one object of names and values, as above: anything else (a list, say) fails the booking with an error naming the file.

**3. Sign in**, once:

```
calendar-ev-charger-booking sign-in
```

A browser opens to sign in to Microsoft (for your calendar and mail), then an Edge window opens on the form: sign in there if it asks. It closes once the form loads. That Edge profile is the tool's own (`edge_profile`), never your everyday browser, and its sign-in persists.

**4. Try it:**

```
calendar-ev-charger-booking book 2026-11-26          # fill in the form and screenshot it; submits nothing
calendar-ev-charger-booking run --dry-run            # what a run would book, ask and rename
```

Check the screenshot (in `screenshots`) shows the right answers. Then:

```
calendar-ev-charger-booking autostart on             # every 15 minutes in working hours, and at logon
```

## Commands

```
calendar-ev-charger-booking config                       create the settings file (if missing) and say where it is
calendar-ev-charger-booking sign-in [--graph-only]       sign in to Microsoft, then to the form in the tool's Edge window
calendar-ev-charger-booking book <date> [--submit]       fill in the form for a day; --submit sends it
                [--start 09:00] [--headless] [--force]   (no --start: the fixed start, or the day's first travel block)
calendar-ev-charger-booking run [--dry-run] [--hook] [--json]   one run
calendar-ev-charger-booking approvals [--dry-run]        only apply the approval emails to the calendar
calendar-ev-charger-booking status                       requests from today on, whether each is approved, and the start rule
calendar-ev-charger-booking autostart on|off|status      the scheduled task
calendar-ev-charger-booking capabilities                 what it honours, one per line (pause)
```

`--config <file>` picks a settings file; otherwise `EV_CHARGER_BOOKING_CONFIG`, then `%APPDATA%\calendar-ev-charger-booking\config.toml`. `book --submit` won't request a day twice unless you add `--force`; use it for a one-off day, or to book a day the run asked you about. `book` waits for a run in progress (the same lock), so the two can't request the same day at once.

## When it runs: `[schedule]`

`autostart on` registers the task from background-tools-lib's shared `[schedule]` table (the library's README,
"[schedule]: the shared scheduling settings", has every key and rule). This tool's defaults, used for any key you
leave out:

```toml
[schedule]
every_minutes = 15        # the task's interval, and at logon (0, with daily_at = "09:00", for once a day)
hours = "07:00-19:00"     # a scheduled run outside these hours does nothing
days = "Mon-Fri"          # ...nor on other days
# at_logon = true, after_unlock_minutes = 0, end_date: as the library describes
```

`every_minutes` is 0 or 5 to 1440. The task records its schedule; **after changing `[schedule]`, run `autostart on`
again**: `autostart status` says when the task no longer matches. `every_minutes`, `daily_at`, `hours` and `weekdays`
at the top level are the old form: still read (each scheduled run logs a line asking to move them), but not together
with `[schedule]`.

The task lives in Task Scheduler's `\right-hand\<your username>\` folder (2.6.0; one registered earlier keeps working
in the root until the next `autostart on` moves it), and `autostart on` or `off` changes only a task that runs this
copy's exe. With `RIGHT_HAND_TASKS=off` set, `autostart` changes nothing (for test machines).

When Task Scheduler refuses a change, or the task belongs to another copy, `autostart` prints the reason on one line
(with "Run `autostart on` again in a minute." where retrying may help) and exits 1 (2.6.2).

## Sharing settings with other tools: `base`

Several tools on the same shared library can keep their common settings in one file, named at the top of each
tool's settings: `base = "base-config.toml"` (relative to the settings file).

- **The base's `[paths]` are variables** for the tool's paths: `EA_LOCAL = "%LOCALAPPDATA%/my-tools"` lets this file
  say `state_file = "%EA_LOCAL%/calendar-ev-charger-booking-state.json"`. They're looked up before the environment.
- **Its other settings that this tool knows, and doesn't set itself, are used**: `login_hint`, `tenant`, `msal_cache`
  and `time_zone`, typically.
- **A table such as `[review]` applies only if this file has that section too**, even with one key: `[review]` with
  `source = "ev"` here takes the queue's `file` and `lock` from the base.

The loader is background-tools-lib's `PyCompat.BaseSettings`.

## Pause

**Every write in your name goes through the pause gate first** (background-tools-lib's
[WriteDoor](https://github.com/gareth-jones-zen/background-tools-lib#writedoor-v01-11-dec-2026)): each form submission
and each travel block renamed for an approval. So `right-hand pause` stops it without touching the scheduled task. It
reads `pause_file` (top level, usually from the base file: by convention `pause_file = "%EA_LOCAL%/pause.json"`) afresh
before each one. Without `pause_file` it's never paused.

| Write | Who | Soft pause (`all` or `calendar-ev-charger-booking`) | Hard pause, or a pause file that won't read |
|---|---|---|---|
| A request submitted by `run` | `auto` | Held: not submitted, not recorded | Held |
| A travel block renamed by `run` or `approvals` | `auto` | Held: not renamed | Held |
| `book <date> --submit` | `hand` | Goes, with one line saying so | Refused, exit 2, nothing recorded or submitted |
| `run --dry-run`, `approvals --dry-run`, `book` without `--submit` | | Send nothing, so never asked; the `book` preview says what the pause means for `--submit` | The same |

- **Re-derived, not replayed.** A request held isn't in the state file, so the first run after the pause books each day
  still ahead that asks for one; a day gone by never is. A rename held is made by the first run after the pause that
  still finds the block needing it (the approval is already recorded).
- **What a held run says:** the log has the door's line for each (`charger request: held, nothing sent (paused (all)
  since ...; by auto)`, `travel block rename: ...`) and `book Mon 16 Nov: held while paused (nothing submitted)`; the
  done line ends `paused: would book 1, rename 1, nothing sent`; `--json` adds `"held": {"booked": [...], "renames": 1}`.
  No question and no review item: nothing is lost.
- **No outbound guard**: the form takes a date, a start time and your car (the outbound-guard design gives this tool
  none).
- **`calendar-ev-charger-booking capabilities`** prints `pause`, one capability a line, for right-hand's `pause status`.

## Settings

```toml
base = "base-config.toml"               # optional (1.2.0): settings shared with other tools, below
settle_minutes = 5                      # optional (2.6.0): quiet retries for this long after a wake or logon (0 to 60, 0 off; usually from the base)
login_hint = "you@example.com"          # your work sign-in
tenant = "organizations"                # optional: your tenant id pins sign-in to one organisation
msal_cache = "..."                      # optional: share another tool's Microsoft sign-in
timezone = "GMT Standard Time"          # Windows name of your time zone, for calendar times (or time_zone)
state_file = "..."                      # optional: what's been requested (default under %LOCALAPPDATA%\calendar-ev-charger-booking)
pause_file = "..."                      # optional: right-hand's pause file, read before every submission and rename (usually from the base); none: never paused
log_file = "..."                        # optional
car_file = "..."                        # optional: your car's details in a file of their own (or [car])
edge_profile = "..."                    # optional: the tool's Edge profile
screenshots = "..."                     # optional: where form screenshots go
keep_screenshots_days = 7               # optional: deleted once their day is this many days past
after_run = ["powershell", "-File", "hook.ps1"]   # optional: run after each run, with a JSON report on stdin

[schedule]                              # when the task runs: see "When it runs: [schedule]" above
every_minutes = 15                      # how often (0 for once a day at daily_at)
hours = "07:00-19:00"                   # ...only between these times
days = "Mon-Fri"                        # ...and only on these days

[booking]
days_ahead = 14                         # how far ahead to look
# start_time = "08:00"                  # optional: a fixed start, every day; without it, when the first travel block ends
slot_hours = 4                          # how long a slot lasts (for the renamed entry)
notice_days = 1                         # the first day considered is today + this
weekdays_only = true

[trigger]
entry = '^\s*travel'                    # regex: which calendar entries are the day's travel block
book = '\bev\b'                         # regex: the entry asks for a slot ("EV" as a word, any case)
label = "Travel block"                  # what to call it in questions
work_plan = "office"                    # the work plan must say this to book; "" to ignore it

[form]
url = "https://forms.office.com/Pages/ResponsePage.aspx?id=YOUR-FORM-ID"
questions = 6                           # how many questions it has: any other number stops the booking
confirmation = "response was submitted|Your response was|Thanks"   # regex: the page after Submit
start_choices = ["07:00", "07:30", "08:00"]   # optional: the start question's times, for rounding up before the form opens

[[form.field]]                          # one per question to fill
question = 1                            # its position on the form, from 1
type = "date"                           # date, choice (a dropdown) or text
value = "{date:%d/%m/%Y}"               # {date:...}, {start}, or any key in car_file; empty is skipped

[approvals]                             # optional: without it, nothing reads the replies
sender = "facilities@example.com"       # who emails the outcome
subject = "electric car charging request"   # text in the subject of every reply
approved = "APPROVED"                   # regex on the subject
declined = "DECLIN|REJECT"              # regex on the subject
date = 'Date\s*-\s*(\d{4}-\d{2}-\d{2})' # regex on the body: the day (yyyy-mm-dd)
start = 'Start Time\s*-\s*(\d{1,2}:\d{2})'  # regex on the body: the start time
point = 'assigned;\s*(.+?\))'           # regex on the body: the charge point
charge_points = ["Charger 1 (Rear)"]    # optional: names to look for if `point` finds nothing
look_back_days = 60                     # how far back to read replies
rename = "Travel; EV – {point}, {start}–{end}"  # the travel block's new subject ({point}, {start}, {end}, {date:...})
# morning_before = 12                   # ignored since 2.7.1 (still accepted): the block that asked for the slot is renamed
set_location = true                     # put the charge point in the entry's location too
chase_next_working_day = true           # ask if the next working day's request isn't approved yet

[review]                                # optional: put each run's questions in a review queue (no section: off)
file = "%LOCALAPPDATA%/my-tools/review.json"   # the queue file
source = "ev"                           # the name its items go under
# lock = "my-tools-review"              # optional: the writers' lock (default: the folder and file name)
```

Paths may use `~` and `%VARIABLES%`; relative paths are relative to the settings file.

**Keep the renamed subject matching `entry`**, and `book` too, so a renamed entry still counts as the day's travel block. The default `Travel; EV – …` does both.

**Only the latest reply for each day counts**, in case a request is revised. Replies are read from every mail folder, so an Outlook rule filing them away makes no difference.

## Quirks worth knowing

**Microsoft Forms:**

- **Forms keeps an unsubmitted draft for each user**, so after a preview the fields come back filled in, and a dropdown shows its last answer instead of "Select your answer". The dropdown is therefore found by its role, never its placeholder text.
- **The date picker swallows the next click** unless it's closed first, so the tool presses Escape after the date.
- **Nothing else can submit a Forms response**: not Graph, not Power Automate. That's why it drives Edge.
- **If the form changes** (a question added or moved), the question count stops the booking rather than filling the wrong boxes. Update `questions` and the fields.

**Approval emails:**

- **Don't read the end time from an approval.** In the process this was built for, the email's "End Time" carries the approval date, month first, not the end of the slot. The tool never reads it: the slot is `slot_hours` from the start.

**Notice:** most schemes ask for at least a day's notice, and spaces can fill up. The run looks from tomorrow (`notice_days`); book further ahead by hand with `book --submit` if you need to.

## The after-run hook

After every run that isn't a dry run (`run --hook`, which the scheduled task uses), `after_run` gets the report on stdin, from the settings file's folder:

```json
{"config": "C:\\...\\config.toml", "questions": ["Thu 26 Nov: Travel block says EV but work plan says remote. Book EV?"],
 "booked": ["2026-11-26"], "failed": [], "summary": "1 booked, 0 failed, 1 question(s)"}
```

It runs even when there are no questions: each run's questions replace the last run's, so an empty list means the earlier ones are settled. Use it to put the questions somewhere you'll see them.

## The review queue

With a `[review]` section, the same runs (`run --hook`, not a dry run) also put the questions in a **review queue**: one JSON file that whatever starts your day (a script, an assistant's session) reads, shows you and clears. It's [background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib)'s `ReviewQueue`, so other tools can share the file.

- **Each question is an item** of type `question`, titled with the question.
- **Each run's questions replace the last run's** under `source`, so a run with none clears them: the earlier ones are settled.
- Writes take a lock between processes and replace the file atomically. If the queue can't be written, the log says why and the run carries on.

```json
{"items": [{"id": "a0d27046", "added": "2026-11-17T08:00:12", "source": "ev", "type": "question",
            "title": "Thu 26 Nov: Travel block says EV but work plan says remote. Book EV?"}]}
```

`[review]` and `after_run` are independent: use either, or both.

## Notifications

A scheduled run notifies only when something needs you: questions, a sign-in needed, or the calendar couldn't be read. **Since 2.1.0 it runs every 15 minutes, so it doesn't repeat itself:** each question is notified once (and again only if it goes away and comes back), a sign-in on the first run that needs one, and any other failure on the third run in a row (not again until a run works). What's been notified is kept beside the state file, as `<state>.notified.json`. If the approval emails can't all be read, the approvals read before the problem are still saved, and the problem is a question. A run that books and renames without trouble is silent; `status` and the log say what it did.

**Quieter just after a wake (2.6.0).** A scheduled run that fails in the first **`settle_minutes`** after the laptop
wakes or you log on (top level, usually in the base file; a whole number from 0 to 60, **default 5**, 0 turns it
off), for a reason that passes by itself (the sign-in not ready, the network, Edge not ready, a file held open, or,
from 2.6.3, Graph throttling: a 429, or a 503 with a `Retry-After`, as every tool runs at once on a wake), isn't
counted or notified: the log says `settle: held, not notified: ...`, and the run tries again after 15 seconds, then
every 30 seconds. Only a failure still there after the window counts, with "(also failing since 08:44, just after
waking)" on its notification. A day is recorded as requested before its form is sent, so a retry never books it
twice. Edge waits up to 2 minutes for a profile another tool has open, and the state files are replaced with retries
while another program holds them, then named in the error.

**Graph reads are retried** (a throttle, a 5xx, a dropped connection; a `Retry-After` waited for up to a minute a try, 2.6.3). **The rename is sent once**: only a throttle (429) or a request that never connected is sent again, because a rename that may have reached Microsoft could send attendees a second update. If Graph answers a rename with a 5xx, times out or drops the connection after sending, the rename may or may not have happened: it isn't resent, that day is a question ("may or may not have worked ... check the entry"), and the other days carry on. The next run re-reads the entry and renames it only if it still needs it, so the question clears itself once the entry is right.

**At most three Outlook requests are in flight at once across all the tools** (2.6.4, background-tools-lib's cap;
Exchange allows about four per app per mailbox, and every tool runs at once on a wake): the calendar and mail reads
and the rename each wait for a slot, held for the call alone; a wait over 5 seconds is logged, and after 2 minutes the
call goes ahead anyway. Waiting for a slot happens before anything is sent, so it never sends a rename twice. The
work plan (`workHoursAndLocations`) isn't capped.

## Where things are

- **State** (`state_file`): each requested day, its start (and, for a start from a travel block, `start_from`: why), when it was submitted and the charge point once approved. It's what stops a day being requested twice.
  - **A day is recorded just before its request is submitted**, and taken off again if the submission fails. So a state file that can't be written after a submission (a scanner or OneDrive holding it) can't lead to the day being requested again; if it can't be written beforehand, nothing is submitted and the run asks you. Writes are retried for a couple of seconds first.
  - If a failed submission can't be taken off again, the day stays marked as requested and the question says so: book it with `book --submit --force`.
  - **If it clicked Submit but saw no confirmation, the request may have gone, so the day stays marked as requested** and the question asks you to check for the approval email. If it didn't go through, book it with `book --submit --force`.
- **Log** (`log_file`): every decision, booking and rename.
- **Screenshots** (`screenshots`): the form as filled in (from the top, so the date and time show), for each preview and submission, and after a Submit that didn't confirm. **Each run deletes the screenshots of days more than `keep_screenshots_days` past** (default 7, in case a booking needs querying; 0 removes them once the day has passed). Nothing reads them back: they're for you, to check a preview or a submission that didn't confirm.

## Building

It's .NET 11, published as Native AOT. It needs [background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib)
checked out beside this repository (or set the `BackgroundToolsLib` property to a checkout elsewhere), then:

```
dotnet test -c Release
dotnet publish src/EvChargerBooking.Console -c Release -r win-x64 -o out
dotnet publish src/EvChargerBooking.Background -c Release -r win-x64 -o out
```

The tests need no network: the calendar and mail are fakes, and the form tests fill a local stand-in in a headless
Edge. Everything they write (the mock form's Edge profile included) goes under one run folder from background-tools-lib's
shared `TestTemp`, `%TEMP%\tool-tests\EvChargerBooking.Tests\<run>\`, removed when the run ends. A tag `v*` builds and
publishes a release.
