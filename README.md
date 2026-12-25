# BackupSync GUI

A small WPF desktop front-end for the [BackupSync](PowerShell/README.md) PowerShell utility.
It shows every configured backup pair, launches or syncs them, and creates new
configurations with the same questions the original setup script asks — plus an
editor for the selection rules.

The PowerShell engine is bundled unchanged inside [PowerShell](PowerShell). All file
copying, hashing, locking, conflict handling and recovery is still done by those scripts;
the GUI only configures, monitors and starts them.

## What it does

* **List of configured backups** — one row per source folder, with the icon of the
  configured application (or of the launcher shortcut), the destination folder, the
  delay and the number of selection rules.
* **Double-click a row** to run the generated `Launcher.backup-sync.lnk`. If the source
  folder has no launcher shortcut, the sync runs on its own instead.
* **Sync now** runs a sync pass for the selected pair, **Sync all** walks the whole list
  one configuration at a time.
* **F5 refreshes the list** — every source, destination and configuration file is re-checked,
  so a drive that was connected or disconnected while the window stayed open is reflected
  immediately.
* **Sync only when the application closes** (checkbox in the details pane) launches the configured
  application straight away and leaves the whole sync to the run after it closes. It is stored in
  `backup_setup.txt` as a `# Launch: sync on close only` comment, so the launcher shortcut honours
  it as well; `Start-BackupSync.ps1 -SkipPreSync` forces it for a single launch.
* **Sync when BackupSync starts** (checkbox in the details pane) syncs that configuration as soon as
  the program starts. The flag is deliberately *not* stored in `backup_setup.txt`: it describes this
  PC, not the pair, so it lives in `%LOCALAPPDATA%\BackupSyncGui\settings.json` and a folder copied to
  another machine keeps its own answer there. The configurations are synced one after another, and the
  footer and a tray balloon report how many finished.
* **Settings** (button in the footer) holds everything that belongs to this PC:
  * **Run a sync when Windows logs on** registers a logon scheduled task (`BackupSync sync at logon`)
    that starts `BackupSyncGui.exe --login`. At logon the window stays out of the way and the
    configurations marked *Sync when BackupSync starts* are synced. The task goes through the
    ScheduledTasks module with *start on battery allowed*, *do not stop on battery* and *no execution
    time limit* — Windows would otherwise default a new task to "only start if the computer is on AC
    power" and "stop the task if it runs longer than three days" — and at limited privilege, so no
    elevation prompt appears. It is re-registered every time the program starts, so a task left by an
    older build is repaired automatically. `--login` is the switch the task passes; starting the
    program by hand never needs it.
  * **Start in tray** launches without a window, **Close to tray** turns the close button into *hide*:
    either keeps a BackupSync icon in the notification area, whose menu offers *Open BackupSync*,
    *Sync every configuration*, *Settings…* and *Exit*. With *Close to tray* off, closing the window
    ends the program.
  * **Change scripts folder…** points the app at a different copy of the PowerShell scripts.
* **Files copied at once** (list in the details pane, 1 to 8) writes a `# Workers: N` comment into
  `backup_setup.txt`. With more than one the engine copies that many files at the same time on a
  runspace pool instead of one after another; deletions, conflict questions, progress and the baseline
  stay on the main thread, because those have to happen in order. The number is clamped to 1..16, and
  `BackupSync.ps1 -Workers N` / `Start-BackupSync.ps1 -Workers N` override it for a single run. Two to
  four is the useful range on an SSD; copying more at once than the disk can serve makes the sync slower,
  not faster, because the read of one file and the write of another then compete.
* **Create synced copy** asks the same question for the first fill of a destination (list next to the delay,
  a few files at a time by default) and writes the number into the configuration it creates. It also reads
  every file twice instead of three times: there is no scan to compare against yet, so the copy hashes the
  bytes while reading them and the read-back that proves the write landed is the only other read.
* **Open source folder** / **Open destination folder** open the pair's folders in Explorer.
* **Add configuration** asks the same questions as `Setup-BackupSync.ps1`: source folder,
  destination folder, application to launch, delay before the second sync, the
  selection rules and finally how long recovery copies are kept. It writes the same
  `backup_setup.txt` (UTF-8 with BOM, CRLF) and creates the same three shortcuts, so the result is
  interchangeable with the script.
* **Recovery copies** are the versions of files the sync replaces or deletes; they are kept in
  `.backup_sync_recovery\<run>\` on both sides. The last step of the wizard offers *keep every run*,
  *keep only the last N runs* or *keep runs newer than N days*, stored as a
  `# Recovery: keep 20 runs` / `# Recovery: keep 30 days` comment in `backup_setup.txt`. A file without
  that comment — every configuration written before the setting existed — keeps everything, and the run
  that is writing the copies is never removed. The details pane shows the choice and the run reports
  what it pruned.
* **Create synced copy** copies a folder into a new destination once and then registers the pair.
  It asks for the source and the destination folder, then shows the same folder picker **Add
  configuration** uses for the rules of the first copy — click files and folders to include, skip or
  link them, or switch to the raw text page — and asks whether to apply them. The `backup_setup.txt`
  template, when the pair needs a custom one, has its own box behind a checkbox, so a line of the
  template is never mistaken for a rule of the copy. Unticking the box copies everything
  instead. Windows asks for administrator rights when the symbolic links are created (unless
  Developer Mode is on), and the copy waits for that answer. The copy streams its progress into the
  window and Explorer opens in the freshly filled destination. A last step then asks which executable
  the launcher should start between the two syncs and how long to wait after it closes; both are
  written into the pair's configuration. The delay applies to the sync after the application
  closes only — the sync before the launch, **Sync now**, **Sync only** and a preview never wait. Finishing creates the configuration, the shortcuts and the
  list entry, so **Sync now** keeps the pair current from then on.

  Paths Windows cannot represent (too long for the destination, an illegal character in a name, a
  reserved device name) stop the copy before a single file moves; the window then offers to copy
  everything else and exclude those paths from the pair.
* **Progress while it runs** — a sync keeps its own console window (that is where the conflict questions
  appear), so **Sync all** and **Create synced copy** follow a small JSON file the engine writes instead of
  that output: one bar for the whole run (operations, bytes and the time left) and a second one for the file
  being copied, read or verified at that moment. The numbers are the engine's own, so the window and the
  console never disagree. `-ProgressFile` is the switch that connects the two.
* **Existing configuration detected** — when the chosen source folder already contains
  `backup_setup.txt`, the wizard offers to either add that configuration to the list
  without touching it, or to configure it again and overwrite it (the old file is kept as
  `backup_setup.txt.<timestamp>.bak`, exactly like the script does).
* **Selection rule editor** — pick files and folders in a tree instead of writing patterns,
  or switch to the plain text editor when a rule needs a wildcard. The tree colours every entry
  by what the current rules do to it, and the estimate below counts what would actually be
  copied. Rules are validated with the same parser the engine uses before anything is written;
  see [Picking files instead of writing rules](#picking-files-instead-of-writing-rules).
* **Destination initialization** — when the destination carries `backup_init.txt` and the
  source has no `backup_version.txt`, the wizard offers the script's opt-in initialization
  and asks what to do about differing files (use destination / keep source / abort).
* **Remove from list** — optionally deletes the files this tool leaves in the source folder
  (the three `*.backup-sync.lnk` shortcuts) and optionally the `backup_setup.txt` itself;
  both choices are explicit checkboxes.

## Picking files instead of writing rules

The rule editor opens in **Pick from folder** mode. Left of the rule list is the source folder,
one level at a time, coloured by what the current rules do to each entry:

* **Click an entry** to include it — it turns green and a `+` rule for its path appears in the rule
  list. **Click again** and it turns red, skipped by a `-` rule. **A third click** removes the rule
  and the entry returns to whatever the other rules say about it.
* **Double-click a folder** (or use its arrow) to open it. A double click takes back the state
  change the first click of the pair made, so opening a folder never changes the selection.
* **Ctrl+click** marks entries without changing their state, **Shift+click** marks a range, and
  then *Include marked* / *Skip marked* apply to all of them at once. *Clear marks* drops the
  marks. The mark is the blue bar on the left of a row, not its colour.
* **Right-click** offers the whole path as an include or skip rule, or — for files — the file's
  extension as a filter: `*.psd` to include every file of that kind, or `-*.psd` to skip them.
  With several entries marked it offers the extension of each of them. This is where you choose
  between an inclusive and an exclusive filter; there is no separate question.
* **Add files…** opens the usual file picker with multi-select, for the case where the files you
  want are scattered over several folders. Only files inside the source folder can be added;
  anything else is reported and ignored, because a rule cannot name a path outside the tree.
* **Rescan** re-reads the folder; **Expand all** / **Collapse all** open or close every folder
  (Expand all stops at 4000 rows so a huge tree cannot freeze the window).

Below the tree is the estimate: how many files and how many bytes the current rules would copy,
against the total in the source folder. It counts on a worker thread and restarts whenever a rule
changes, so the window stays usable while it works. Two things are worth reading there:

* a **link or junction** that no `$` rule covers is named, because the engine stops the whole sync
  on those instead of silently skipping them;
* folders that could not be read are named too, instead of being counted as empty.

The rule list on the right shows every rule as text — `+`, `-`, `$` and the pattern — so the tree
and the file always agree. `+` adds whatever is typed in the box beside it (a bare pattern means
include), `−` removes the selected rows. **Raw text** switches to the plain editor with Undo/Redo
and `Ctrl+Z` / `Ctrl+Y` / `Ctrl+S` for the cases the tree cannot express, such as `**/cache/**`;
switching back parses what is there and refuses to continue on a line the engine would reject.
Comment lines (`# …`) are kept and written back above the rules.

Rules created by clicking are exact paths, which is what makes the file readable: a folder rule
covers everything under it, a file rule covers that one file, and a rule naming something that no
longer exists simply stops matching. Extension filters are the only wildcard the picker writes,
and only because they have to be.

## Requirements

* Windows 10 or 11, x64.
* Windows PowerShell 5.1 (part of Windows). No extra modules, no administrator rights.
* The .NET 8 desktop runtime if you use the framework-dependent build, or nothing at all
  for the self-contained one.

## Running

Unpack the artifact anywhere and start `BackupSyncGui.exe`. The `PowerShell` folder with
the scripts must sit beside the executable — the release zip already has that layout.
If it is missing, the app asks for the script folder once and remembers it
(`%LOCALAPPDATA%\BackupSyncGui\settings.json`).

The list itself lives in `%LOCALAPPDATA%\BackupSyncGui\configurations.json`; the per-folder
state that matters (`backup_setup.txt`, `backup_version.txt`, shortcuts) stays where it
always was, inside the source and destination folders.

Unhandled errors are appended to `%LOCALAPPDATA%\BackupSyncGui\crash.log` together with the
build SHA shown in the window title, so a report can be matched to a CI artifact.

## Building

The repository builds with the .NET 8 SDK for Windows:

```powershell
dotnet build src\BackupSyncGui\BackupSyncGui.csproj -c Release
dotnet publish src\BackupSyncGui\BackupSyncGui.csproj -c Release -r win-x64 --self-contained false -o publish
```

`dotnet publish` copies the `PowerShell` folder next to the executable. CI runs the same
commands on `windows-latest` and uploads `BackupSyncGui-win-x64.zip` as an artifact named
`BackupSyncGui-win-x64`.

## Icon

`src/BackupSyncGui/Assets/App.ico` is the mark used everywhere: it is embedded as the
executable icon (`ApplicationIcon` in the project file), so Explorer, the taskbar, Alt-Tab
and the window title bar all pick it up automatically. It contains ten sizes from 16 to
256 px, each rendered natively rather than resampled.

The icon is generated, not hand-painted: [tools/generate-icon.py](tools/generate-icon.py)
draws it with Pillow only (no SVG toolchain, no binaries checked in by hand) and writes
`App-256.png` as a preview. Change the geometry constants at the top of that script and
run `python tools/generate-icon.py` to regenerate both files.

## Notes and limitations

* A sync run opens its own console window on purpose: the engine asks questions when it
  finds conflicting files, and those prompts need a real console.
* The GUI is a thin layer. It does not re-implement any sync logic, so behaviour, safety
  checks and recovery semantics are exactly those documented in
  [the PowerShell README](PowerShell/README.md).
* The list only contains folders you added through this app or through the wizard; it is
  not a filesystem scan for `backup_setup.txt`. Point **Add configuration** at an existing
  source folder and choose *add it to the list* to bring an older configuration in.
