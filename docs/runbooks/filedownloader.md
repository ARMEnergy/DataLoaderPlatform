# Runbook: FileDownloader

FileDownloader fetches vendor files onto the AssetRisk shares for `ExcelParser` and
`API_Loader`. It replaces the four `\ETL Tools\FileDownloader *` tasks. Design:
[`docs/design/FileDownloader.md`](../design/FileDownloader.md). Sources:
[`docs/apis/FileDownloader.md`](../apis/FileDownloader.md).

| | |
|---|---|
| Runs | Hourly at :47, plus 12:37, 12:57 and 13:07 Central (dispatcher, `core.LoaderScheduleCron`) |
| Wells Fargo / Platts PipelineFlows | only in the 06:xx and 18:xx (WF) / 06:xx (Platts) runs: `RunHoursCentral` |
| Log | `C:\ETL_Tools\DataLoaderPlatform\Log\FileDownloader.log` |
| Per-file record | `core.LoadLog` (LoaderName `FileDownloader`) and `Mako.download.FileDownloader_File` |
| Alerts | failure email at the end of a run; watchdog `MaxGapHours` 3 |
| Config | `Loaders:FileDownloader` in the release's `appsettings.json`; secrets in `core.Param` (LoaderName `FileDownloader`) |

## Day-to-day

**"A file didn't arrive."** Check, in this order:
1. `Log\FileDownloader.log`. Each source logs `N matching remote file(s), M already at
   destination, K to fetch`, or `not due this run` outside its hours.
2. `SELECT TOP 50 * FROM Mako.download.FileDownloader_File WHERE SourceName = '<source>' ORDER BY DownloadedAtUtc DESC;`
3. Failed units: `core.LoadLog` rows for `FileDownloader` with `Success = 0`. The error text
   names the source and file.

**Status meanings.** `Downloaded`: fetched this run. `AlreadyPresent`: the file was on the
share already, so nothing was fetched (the Link queue row is still stamped). `NotFound`: the
vendor says the document doesn't exist (for example, a report that wasn't published). That is
not a failure, and the queue row gets `IsNotFound = 1`.

**Re-fetch a file.** Delete or rename it on the share.
- **Link file:** also set `DateDownloaded = NULL, IsNotFound = NULL` on its queue row. The next
  run fetches it, because Link units are keyed per run and the queue decides what is pending.
- **Listing-source file:** it stays skipped once its `core.LoadLog` unit
  (`sftp:<Source>:<FileName>`) has succeeded. There is no reload tool yet (see the parked
  force-reload proposal).

⚠ Changing a listing source's `LocalFileName` re-keys it and re-fetches its whole history
(about 40 GB for Platts). Changing its `DestinationPath` fetches nothing into the new
folder, because the keys are already settled.

**"Rejected" units.** When a vendor file name can't be used on Windows, or a Link source's
queue can't be read, enumeration reports one failing unit for it, and the rest of the
source still runs. The `core.LoadLog` error text says what's wrong. It fails every run until
the source is fixed.

**`.partial\` folders.** Each destination gets a hidden `.partial\` subfolder. Downloads are
written there and then renamed into place. A leftover in it comes from a killed run and is
deleted after 12 hours. Don't point a consumer at it.

**Run now.** `EXEC core.usp_RequestLoaderRun @LoaderName = N'FileDownloader', @Reason = N'...';`
An on-demand run ignores `RunHoursCentral` and runs every enabled source. 🔒 This is a PROD
write.

**Add a Link source.** Insert a `download.FileDownloader_Info` row and its queue view, as
before. No deployment is needed. A source that needs headers or "not found" body text gets
an entry under `Loaders:FileDownloader:LinkSources` (that part ships with a release). For a
secret in its URL, write `{{secret:Name}}` in `BaseURL` and add `core.Param`
(`FileDownloader`, `Name`).

**Enable SPP or Argus.** Set the source's `Enabled: true`. Set `SppFtpPassword` (SPP) or
`ArgusFtpUsername`/`ArgusFtpPassword` (Argus) to `SEE_DB` in `appsettings.json`. For SPP, add
the `core.Param` row; 004 already copied the Argus rows. Then release. ⚠ If you set `SEE_DB`
without the row, the whole loader fails at startup.

**Rotate a credential.** Update `core.Param`. ⚠ Platts and Argus share their vendor accounts
with the Platts and Argus loaders: update both loaders' rows. Re-running
`sql/FileDownloader/004` re-copies them (it needs the Wells Fargo values filled in again).

## Cutover from the legacy app (one-time)

🔒 Every step is a PROD write for the owner to run. Do them in order, in one window, with
the work committed and pushed to `master` first.

1. **SQL, Mako**, in SSMS: `sql/FileDownloader/001`, `002`, `003`. All three are
   creation-guarded or `ALTER`, so re-running is safe. They add one table, one type and
   three procs, and touch nothing the legacy app uses.
2. **SQL, DataLoaderPlatform:** `sql/FileDownloader/004`. Fill the Wells Fargo username and
   paste the key text from
   `\\arm.local\data\AssetRisk\Models\Wells Fargo\Key\wf_key_20240808`. Close SSMS without
   saving. Expect 6 rows.
3. **Stop the legacy app** on `ARMH-OPSDB01`. Make sure no instance is mid-run (State not
   `Running`):
   ```powershell
   Get-ScheduledTask -TaskPath '\ETL Tools\' -TaskName 'FileDownloader*' | Select TaskName, State
   'FileDownloader Link','FileDownloader SFTP','FileDownloader Click','FileDownloader FTP' |
       ForEach-Object { Disable-ScheduledTask -TaskPath '\ETL Tools\' -TaskName $_ }
   ```
4. **SQL, Mako + DataLoaderPlatform:** `sql/FileDownloader/005` (moves Quantum's token).
   It must run after step 3, because the legacy app can't read the placeholder.
5. **Release:** `.\scripts\Release.ps1` from a dev machine. First add
   `"FileDownloader": { "MaxGapHours": 3 }` back to `Platform:Watchdog:Loaders` in `appsettings.json`.
   It was taken out on 2026-12-18 so the release of the six API_Loader conversions would not report a
   loader that is not deployed yet as overdue every hour.
6. **Launcher:**
   ```powershell
   Invoke-Command -ComputerName ARMH-OPSDB01 { & C:\ETL_Tools\DataLoaderPlatform\scripts\Generate-Launchers.ps1 -LoaderNames FileDownloader -PlatformRoot C:\ETL_Tools\DataLoaderPlatform }
   ```
7. **Schedule:** `sql/Core/hotfixes/2026-12-11_AddFileDownloaderSchedule.sql`. The dispatcher
   starts the loader at the next :47.
8. **Check:** the first run should log `Link: N pending` for each source, and
   `WellsFargo: not due this run` outside 06/18. To verify the SFTP sources without
   waiting, request an on-demand run (above). It should report `144 … already at destination,
   0 to fetch` for Wells Fargo and `154 … 154 already at destination` for Platts.

**ERCOT (Link source 1) stays inactive.** Once the ERCOT loader has switched (`docs/runbooks/ercot.md`,
design `docs/design/ERCOT.md` §10 step 8.2), `download.FileDownloader_Info` Id 1 is `IsActive = 0` for
good: the ERCOT loader downloads and parses the MIS documents itself. Do not re-activate it during this
cutover or later; only an ERCOT rollback (its runbook, downstream first) does.

**Rollback:**
1. `UPDATE core.LoaderSchedule SET IsEnabled = 0` for `FileDownloader`.
2. Re-enable the Link and SFTP legacy tasks.
3. Restore Quantum's `BaseURL`. Swap the placeholder for the value without displaying it:
   ```sql
   USE [Mako];
   UPDATE download.FileDownloader_Info
       SET BaseURL = REPLACE(BaseURL, N'{{secret:QuantumToken}}',
                     (SELECT [Value] FROM DataLoaderPlatform.core.Param WHERE LoaderName = 'FileDownloader' AND ParamName = 'QuantumToken'))
       WHERE Id = 17;
   ```
4. Leave the new objects in place (they're inert), or run `sql/FileDownloader/999` to drop them.
