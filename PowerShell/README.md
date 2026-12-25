# BackupSync for Windows

A single shared PowerShell utility, with per-folder settings and movable Windows shortcuts.
Requires Windows PowerShell 5.1 (included with Windows) and writable filesystem folders.
No Python, extra modules, scheduler, or administrator rights are required.

## Quick start

1. Keep this entire utility folder in one stable location. A UNC network path works, provided that share is available when you launch it.
2. Double-click `Setup-BackupSync.cmd`. Alternatively pass a source folder:
   `Setup-BackupSync.cmd "D:\Games\Example"`
3. Browse for the source and a dedicated destination folder, choose an executable from the numbered list or its **Browse** option (0 for none), and choose a delay (default 10 seconds).
4. Edit `backup_setup.txt` in the source to add selection rules, if needed.
5. Setup opens the source folder with `backup_setup.txt` selected. Double-click `Launcher.backup-sync.lnk` to sync, launch the app, and sync again after it closes. `Sync only.backup-sync.lnk` syncs without launching, and `Backup folder.backup-sync.lnk` opens the selected destination. Copy any shortcut to your desktop or anywhere else.

The action shortcuts point to the one central script and pass the source as an explicit argument. When an executable is selected, both action shortcuts use its icon. Their location and your current working directory do not determine what gets synced. Moving the central utility folder requires recreating the shortcuts.

For a read-only first review, run in PowerShell:

```powershell
& '\\server\share\BackupSync\Start-BackupSync.ps1' -Source 'D:\Games\Example' -Preview
```

For manual sync:

```powershell
& '\\server\share\BackupSync\Start-BackupSync.ps1' -Source 'D:\Games\Example' -SyncOnly
```

Use your actual central script path in these commands. `Start-BackupSync.ps1` keeps the window open on errors and closes automatically on success. `BackupSync.ps1` is the engine for terminal use and automation; it returns exit code 1 on failure. Declining, skipping or intentionally aborting a review returns 0. There is no completion pause.

## Initialize a new source from the destination

Put `backup_init.txt` in the destination folder. It contains only selection rules, for example:

```text
+bin
+Saves
+*.ini
-**/cache/**
-*.tmp
```

When you run `Setup-BackupSync.cmd` and select that destination, setup offers to initialize the source if the source has no `backup_version.txt`. Accepting copies matching files and selected empty folders **from destination to source**, before the executable selection list is built. Newly copied executables can therefore be selected as launchers. Declining continues ordinary setup. If either condition is absent, no initialization prompt appears.

The `+`, `-`, `*`, `?`, and `**` semantics are the same as normal sync. Blank lines and `#` comments are supported, with no destination, executable or delay lines. No `+` rules means include everything except exclusions; an empty file selects all ordinary files.

Initialization never deletes source-only files. If a matching existing source file has different content, choose destination, keep source, or abort setup. Destination replacements keep a recovery copy of the previous source file. Conflict choices are collected before copies begin, so aborting review leaves user files untouched. Both roots are locked during initialization and copy hashes are checked, just as in normal sync.

The destination's `backup_version.txt`, `backup_setup.txt`, and `backup_init.txt` are not copied. Initialization does not create a version baseline: the first normal sync establishes it using `backup_setup.txt`. Initialization rules and normal sync rules are independent; edit the new `backup_setup.txt` if you also want to restrict future syncs. `backup_init.txt` remains at the destination and is always excluded from normal sync. The prompt belongs to the setup wizard, not the regular launcher. If setup is repeated before the first normal sync, the missing source version file can trigger the offer again.

Keep `BackupSync.Common.ps1` alongside the setup and sync scripts; they share the filtering and verified-copy functions in that file.

## Create a synced copy of a folder

`New-SyncCopy.ps1` fills a new destination in one pass and leaves a working pair behind:

```powershell
& '\\server\share\BackupSync\New-SyncCopy.ps1' -Source 'D:\Games\Example' -Destination 'E:\Backup\Example'
```

It copies every selected file, recreates the selected folders, writes the pair's `backup_setup.txt` inside the source folder, and writes no version baseline: the first normal sync establishes that, exactly as after a manual setup. The destination must exist already and must not overlap the source. `-CopyAll` ignores `create_copy_setup.txt` and copies everything; `-SetupFile` reads a setup file kept somewhere else. The exit code is 0 only when the copy and the configuration both succeeded.

`create_copy_setup.txt` is optional and lives in the source folder. Above the template it uses the same rules as `backup_setup.txt`:

```text
+Saves
+*.ini
-**/cache/**
-*.tmp
$**/roms/**
$**/*.iso

# backup_setup.txt template
{Destination}
Example.exe
10
+Saves
$**/roms/**
# end backup_setup.txt
```

- The rules decide what the first copy carries. No `+` rule means every file; exclusions still apply.
- A rule that starts with `$` is a link rule. Those paths are not copied: the destination receives a link to the source, so the bytes exist once and both folders read the same data. Link rules are excluded from normal sync on both sides, so later runs never turn a link into a copy, and a linked folder is never walked into.
  - `$roms` names a folder, so the destination gets **one link for the whole folder** (a junction when a symbolic link is refused, which needs no administrator rights on a local volume). Nothing inside it is copied file by file.
  - `$**/roms/**` names the files inside, so each matching file is linked on its own — the destination keeps real folders around them.
  - On the file level a symbolic link is tried first, then a hard link (same volume, no rights). When Windows refuses both, the run asks for administrator rights once and lets `New-SyncLinks.ps1` finish the links.
  - If a real folder already sits where a folder link belongs, its files are compared with the source: byte-for-byte duplicates are deleted so the space comes back, anything else is moved into `.backup_sync_recovery` first.
  - A link only resolves while the source folder is reachable from the same computer, and it protects nothing against disk loss; keep them for emulator images you want to use directly from the copy folder.
- The block between `# backup_setup.txt template` and `# end backup_setup.txt` becomes the pair's `backup_setup.txt`, with `{Destination}` and `{Source}` replaced. It follows the same layout as any configuration: destination first, then the executable (leave the line empty for manual sync), then the delay, then the rules. A comment cannot sit between those settings; keep comments below them. Missing settings are filled in with an empty executable and a 10 second delay, and a template that cannot be read as a configuration is refused before anything is copied. When its first effective line is not a rooted path, the destination, an empty executable slot and a 10 second delay are prepended. Without a template the setup rules above also become the pair's rules. A template whose first line does not resolve to the chosen destination is refused instead of silently syncing the wrong folder.
- A template decides the pair's rules, so a `$` rule that the template does not repeat is appended to the generated `backup_setup.txt`. Without it the next sync would meet its own links as unknown reparse points and stop; the script prints what it added.
- Windows only allows administrators to create file symbolic links unless Developer Mode is on, and a hard link needs both folders on one volume. The copy tries a symbolic link, then a hard link, and when both are refused it starts `New-SyncLinks.ps1` once with `RunAs`, which shows the usual permission prompt and finishes the remaining links as administrator. Declining the prompt stops the copy with an explanation instead of leaving half-linked folders. `New-SyncLinks.ps1 -Source <folder> -Destination <folder> -LinkRulesBase64 <base64 rules>` can also be run by hand to repair links afterwards.
- The file itself is reserved: it is never copied and never synchronized, exactly like `backup_setup.txt`, `backup_init.txt` and `backup_version.txt`.
- Before anything is copied, every selected path is checked against what Windows can represent: the destination path may not reach 260 characters (the copy root is often deeper than the source root, so a path that works in the source can be too long once written), a name may not carry `<>:"|?*` or a control character, may not end with a dot or a space, may not exceed 255 characters, and may not be a reserved device name. Every offender is listed with the reason and nothing is written, because a copy that dies on file 4000 of 5000 leaves a half-filled destination.
- `-SkipInvalid` copies everything else instead and prints what it skipped. Each skipped path is also written into the pair's `backup_setup.txt` as a `-` rule, so the very first sync does not stop on the same path again.
- A run that stops prints the path it died on together with the destination path length, and every `Copied` line names the file it wrote, not just the destination root.

- Files that already exist in the destination are replaced, and the replaced version is kept under `.backup_sync_recovery`, so running the script again is safe. If the source folder matches something that is already a link in the destination, that link wins and no bytes are copied.

## backup_setup.txt

Example:

```text
E:\Backups\Example
Example.exe
10
+Saves
+Profiles
+*.zip
-Saves/cache
-**/temp/**
-*.log
# Script: \\server\share\BackupSync\BackupSync.ps1
```

- Line 1: destination folder. An absolute path or UNC path is recommended; relative paths resolve from the source. Environment variables such as `%USERPROFILE%` expand.
- Line 2: optional executable path, relative to the source or absolute. Leave blank for manual sync. Do not put arguments or an entire command here.
- Line 3: optional nonnegative delay in seconds. Blank or omitted means 10. Applies before scanning even in manual mode. Preview skips it.
- Remaining lines: `+` includes and `-` excludes. Blank lines and `#` comments are accepted after the positional settings.

When omitting the executable but supplying a delay, keep an empty second line. Rules may start immediately after the destination or executable if later settings are omitted. To omit both optional settings, rules can begin on line 2. The wizard always writes both slots, avoiding ambiguity. A script path belongs in a `# Script:` comment, not a positional line. Only an actual shortcut or command launches the script; the text file is configuration.

Selection rules apply identically in both directions:

- No `+` lines: include all files, then remove exclusions.
- With `+` lines: include only those matches, then remove exclusions within them.
- `Saves` selects any directory/file named Saves and its descendants, anywhere in the tree.
- `Saves/*.dat` matches DAT files directly inside root Saves (and descendants of a matching directory).
- `*.zip` matches ZIP files at every depth; `?` matches one character.
- `**` spans directories. `**/cache/**` matches cache contents at any depth, including root cache.
- Rules containing `/` are anchored at the source/destination root. Use `/` or `\` as separators. Matching is case insensitive. These are glob rules, not regular expressions; character classes such as `[ab]` are not supported.

The setup, initialization and version files at each root, recovery directories, lock files, temporary sync files and generated `*.backup-sync.lnk` shortcuts are always excluded. Other files, including executables, are synced unless excluded by your rules.

## How changes and conflicts are detected

`backup_version.txt` is JSON despite its .txt extension. It stores SHA-256 hashes of the last agreed files together with their size and last write time, a sync ID, generation, UTC audit time, and a map of computer names to sync counters. Do not edit it manually. Hash snapshots determine changes; computer counters alone cannot distinguish editing from deletion, and timestamps can be misleading across computers.

Hashes decide every direction, but they do not have to be recomputed from disk on every run. When a file's size and last write time still match the recorded values, its stored hash is reused and the file is not read at all, which turns a repeat sync of an unchanged folder into a directory walk. Everything a run actually touched gets a fresh record before the new baseline is written: a copy has already hashed the bytes it wrote, and that hash is recorded with the new file's own size and write time instead of reading the file again, while a path the run deleted is dropped. The recorded hashes therefore describe what is really on disk. To ignore the stored metadata and re-read every file on both sides:

```powershell
& '\\server\share\BackupSync\Start-BackupSync.ps1' -Source 'D:\Games\Example' -SyncOnly -Rehash
```

Use `-Rehash` when something outside this utility may have rewritten a file without changing its size or its write time; some patchers, archival tools and virtualisation tools do exactly that. Metadata written by earlier versions is still read and is upgraded the first time it is rewritten.

| Source versus baseline | Destination versus baseline | Result |
| --- | --- | --- |
| Same | Same | No file operation |
| Changed | Same | Copy source to destination |
| Same | Changed | Copy destination to source |
| Changed identically | Changed identically | Accept identical content |
| Changed differently | Changed differently | Ask source / destination / skip / abort |
| Missing | Unchanged | Ask delete destination / restore source / skip / abort |
| Unchanged | Missing | Ask delete source / restore destination / skip / abort |
| Edited | Missing (or vice versa) | Conflict; ask which side to use |

The first sync has no baseline: files on only one side are added to the other, with no inferred deletions; different contents at the same path prompt. Choosing a missing side in a conflict still requires separate deletion approval. All choices are collected before changing user files. Abort during review leaves user files untouched. A skipped conflict or declined deletion retains its previous baseline and is reconsidered next time.

For multiple PCs, each source retains its last agreed snapshot. It can detect edits that another computer has uploaded to the shared destination since its own last sync. A new source without metadata conservatively merges with the existing destination, without inferring deletions. Use the same destination for one logical set of files. Each source folder belongs to one sync set.

If destination metadata disappears or pair IDs disagree, the script stops. Check that the intended drive/share is connected. To intentionally merge current contents again without inferring deletions:

```powershell
& '\\server\share\BackupSync\Start-BackupSync.ps1' -Source 'D:\Games\Example' -SyncOnly -RebuildBaseline
```

Rebuild asks for confirmation, treats unmatched files as additions and prompts on differing contents. It also recovers from malformed metadata. It does not select an authoritative side or silently delete unmatched files. Rebuilding creates a new sync ID; other PCs from the previous sync set must also rebuild conservatively before joining it again.

## Recovery and operational details

Before an overwrite or approved deletion, the previous file is copied to `.backup_sync_recovery\<timestamp-id>\<original-relative-path>` on that same side. Copy hashes are verified. Old version files are retained there too. To restore, copy a recovery file to its original location and run sync, reviewing any conflict. Recovery copies are never automatically deleted; clean up old recovery folders manually when you no longer need them. Keep additional offline backups for disk loss.

Copies are staged in the target directory and replaced using Windows file replacement. If the filesystem/share does not support replacement, sync stops with the original target preserved. A full sync is not a transaction: failure can leave already completed file operations in place. Re-running reconciles remaining differences; inspect both sides after an interrupted metadata update and rebuild if needed.

Both roots are locked against concurrent runs of this utility during each sync phase. Ordinary apps do not honor these locks. The script rechecks file hashes after review and verifies every copy it writes - the bytes are hashed as they are copied and then read back from the destination - but cannot provide a filesystem snapshot or eliminate every race with a live writer. Close other writers and avoid simultaneous edits during sync. The destination must already exist; the wizard's folder picker can create a dedicated folder. An offline destination stops a Sync-only run, but the launcher logs the problem and still opens the application.

The launcher first synchronizes pending changes so updates from another computer are available before the application starts. It then waits for the newly launched application, or existing processes with the exact configured executable path, and performs another sync after the configured delay. Launchers that delegate work to unrelated services or detached processes may need the actual application EXE selected instead. If the destination is unavailable before launch, the application still opens; after it closes, the launcher tries again and waits for Enter to close or `R` to retry while the destination remains unavailable.

Selected empty directories are created on both sides. Empty directories are never deleted automatically. File renames are handled as an addition plus a separately approved deletion. File-versus-directory collisions stop safely for manual review. Links, junctions and other reparse points anywhere under the scanned roots stop sync; do not use this utility on trees containing those (including cloud placeholder files). It synchronizes ordinary file contents, not NTFS permissions, alternate data streams or filesystem snapshots. SHA-256 scanning reads all selected file contents each run.

Preview is read-only and does not acquire locks, launch the application, sleep, create directories, or update metadata. It can be run while another operation is active, but its results are only a view of what was readable during the scan.

## Progress

A sync and a first copy draw two bars in their console window:

* **Backup sync** — the whole run: how many operations are done, how many bytes are behind and how many are
  still to move, and an estimate of what is left. The estimate is measured over the run, so one big file
  going to a network folder no longer looks like a hang.
* **Copying files** — the file in hand right now: bytes copied, bytes total, the current rate and the time
  that file still needs. The same bar reports **Reading** and **Verifying**, because hashing a large file
  takes as long as copying it.

Files smaller than 8 MB are copied and hashed with one native call, as before; anything larger goes through
a 4 MB buffer so the bar can move, and the buffer hashes each block on its way past. Both bars need a console:
in a host without one they draw nothing and cost nothing.

That single hash does three jobs - it is what the copy verification compares, what proves the source was
still the file the scan approved, and what the closing scan records for the next run - so a file being
copied is read **three** times in total: once to compare it with the other side, once to copy it, and once
more to read the copy back from the destination and prove the write landed. Copying a 1.2 GB file into an empty folder used to read it six
times over (before the copy, during it, to verify, and twice again for the new baseline) and now reads it
three times; on the same fixtures that is 42 s down to 17 s.

`-ProgressFile <path>` writes the same numbers as a single line of JSON, at most every 300 ms, for a caller
that has no console of its own (the GUI's **Sync all** and **Create synced copy** windows read it).
`Start-BackupSync.ps1` passes the switch on to every engine call it makes, so one file follows a whole
launch: the sync before the application starts and the sync after it closes.

A **first synced copy** takes the same `-Workers` switch and defaults to a few files at a time (never more
than four, and never more than the machine has cores), because it is the slowest thing a pair ever does. It
also reads each file twice instead of three times: with no approved scan to compare against, the copy hashes
the bytes as it reads them and the read-back that proves the write landed is the only other read. What used
to be "hash the source, copy the source, hash the copy" is now "copy and hash, hash the copy". A source that
changes during that one read leaves a torn copy rather than a stopped run - the baseline written from the same
hash makes the next sync see the difference and copy the file again. The number is written into the
configuration the copy creates, as `# Workers: n`.

`-Workers <n>` (or a `# Workers: n` comment in `backup_setup.txt`, which the GUI writes) copies several
files at the same time on a runspace pool instead of one after another. Only the copies are spread out:
the deletions with their recovery copy, the conflict questions, the progress bars and the baseline stay on
the main thread, because each of those has to happen in order. A worker draws no bar and writes no progress
file - the main thread publishes both from the completions it dequeues, so two workers cannot overwrite each
other's numbers. A failed copy stops the run only after every worker has stopped, and the hash each worker
returns is what the closing scan records, so the copied file is not read again. The number is clamped to
1..16 and defaults to 1, which is the loop it always was. On the two-core test machine 304 files (four of
them 9 MB) went from 11.8 s to 9.0 s with four workers; the useful range is 2-4, since more workers than the
disk can serve spend their time waiting for each other.

## Verification

`Test-BackupSync.ps1` runs integration checks in newly created TEMP folders under Windows PowerShell 5.1. It covers two-way copying, clock differences, recovery, repeat conflicts, deletion approval, edit/delete conflicts, wildcard rules, empty folders, metadata recovery, multiple-PC histories, and wrapper argument forwarding. Test fixtures remain in TEMP for inspection.


`Test-SyncCopy.ps1` covers the first synced copy, including the elevated link helper: copying with no setup file, `+`/`-` selection, `$` link rules and their targets, template rendering into `backup_setup.txt`, the copy-everything switch, replacing an existing copy with a link while keeping the recovery copy, the first sync afterwards (which must leave the link and its baseline alone), re-running the copy, and the folder guards.

`Test-Initialization.ps1` adds initialization checks for filtering, opt-in, existing versions, conflicts, recovery, aborting, metadata exclusion, executable discovery after copying, and the first normal sync. Its setup integration check substitutes the interactive folder picker and answers while exercising actual config/shortcut creation.
