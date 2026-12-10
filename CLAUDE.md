# Notes for AI assistants working in this repo

- Shares the DailyScheduler database (scripts live in vannilaa/DailyScheduler `sql/`), `WorkCalendar.cs` and the Selisih Waktu sign rule (minus = ahead of plan, plus = late) with DailyScheduler. Keep them in sync.
- Sticker and box serials use the line code from `SerialCode.cs` (line prefix + hex line number, e.g. E1, WA; the map code when the line has no prefix), not the map code. DailyScheduler has the same rule in `SerialCode.cs`: keep both in sync. `map_code` stays the key of the line everywhere else. Needs `line_production.line_group_prefix` (DailyScheduler `sql/027`).
- There is no .NET SDK in the cloud workspace: code is not compiled there. The owner builds in Visual Studio.
- **Save the owner's tokens:** push at most ONCE per task, in a single commit. Clone shallow (`--depth 1`), read only the files the task needs, and don't re-read files you just edited.

## Before changing anything (checklist, learned the hard way)

1. **Read before assuming.** Before building on a file, script or column, open it and check it is real:
   - A file in a local clone may be uncommitted from an earlier session. Run `git status` and check `git ls-remote` / `git log origin/master -- <file>` before telling the owner "it already exists". (This happened: `018_box_trial.sql` sat uncommitted and the owner never had it.)
   - Read the header notes / doc comments of the scripts and classes you touch. They state the rules (run order, which login, what a column means).
2. **Check SQL against the real schema, not memory.** Every new column / foreign key must match the type of what it references. Look it up in the `CREATE TABLE` in DailyScheduler `sql/` (e.g. `sticker_scan.id` and `print_sticker.id` are **BIGINT**, `box.id` is INT) or ask the owner for `describe_schema.sql` output. The C# reader must match too (`GetInt64` for BIGINT).
   - New scripts: next free number, same style as 010/018 (idempotent, one transaction, `THROW` on missing prerequisites, permissions for `scheduler_app`, read-only check at the end).
   - Add every new script to `sql/README.md` in the same commit and say which app commit needs it.
   - Commit the script in DailyScheduler **before** pushing app code that reads the new columns. Otherwise the app's queries fail and grids go empty.
3. **Respect the structure from the refactor.** Files are split by topic. Put new code in the right file and don't grow one big file:
   - LineProductionWPF (`9bd48a7`, `66e7121`): `SchedulerDb.Boxes/Scans/Schedule.cs`, `DashboardProduksiELRWindow.Scan/Printer/Render/Activity/Web.cs`, label drawing in `BoxLabelPrinter.cs`, errors through `AppLog`, user-visible events through `ActivityLog.Add(kind, msg)` ending in " oleh <Checker>".
   - DailyScheduler (`7d165d1`, `d5141e4`): `Database.*.cs` and `MainWindow.*.cs` split by topic (e.g. schedule rows in `MainWindow.Rows.cs`).
   - Follow what is already there: UI texts in Indonesian, comments in English, the same colours as the existing ones (spare part purple `#E9D5FF`, Trial yellow `#FEF08A`).
4. **Lint.** There is no .NET SDK in the cloud workspace, so code can't be compiled there. Follow `.editorconfig` and the `lint.yml` workflow (use the `lint-dotnet-wpf` skill if it is listed). Don't leave unused variables or usings, and watch nullable warnings.
5. **Re-read your own diff before committing.** Check types, nulls and names that clash with WPF types (e.g. a method called `CheckBox()`). Tell the owner plainly what was not compiled or tested.
6. **Keep both apps in sync.** A change to a shared table, the work calendar, or the Selisih Waktu rule must be checked in the other repo as well.
