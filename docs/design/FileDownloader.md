# FileDownloader — design

**Owner:** ARM IT (Yaroslav Chekhuta). **Environments:** PROD only, on `ARMH-OPSDB01` under
the dispatcher (`ScheduleSourceId` 2), like every loader. **Data:** Mako `download.*`
(read, stamp, manifest) and files on `\\arm.local\data\AssetRisk\Models\...`. Vendor
behaviours are in [`docs/apis/FileDownloader.md`](../apis/FileDownloader.md); operations are
in [`docs/runbooks/filedownloader.md`](../runbooks/filedownloader.md).

```
             ┌──────────── FileDownloaderModule.RunAsync (one run, pipelines in sequence) ───────────┐
             │                                                                                       │
 Link        │ LinkWorkUnitProvider ──► LinkSourceReader ──► LinkQueueStampingSink                   │
 (Mako queue)│  usp_Sync_Download_Links  HTTP GET (retry,      ├─ FileDownloaderFileSink → usp_Merge… │
             │  Info + queue views       per-attempt timeout)  └─ usp_StampFileDownloaderRow          │
             │                                                                                       │
 Listing ×N  │ ListingWorkUnitProvider ──► ListingSourceReader ──► FileDownloaderFileSink            │
 (SFTP/FTP)  │  hour gate, list/walk dirs,  one SSH/FTP session                                      │
             │  skip files already on share per transfer                                             │
             └───────────────────────────────────────────────────────────────────────────────────────┘
                            every write: <name>.<guid>.partial → size check → rename
```

## Decisions

| # | Decision | Why |
|---|---|---|
| 1 | One pipeline for Link plus one per listing source, aggregated like Platts' feeds. | If one vendor is down, only its pipeline fails, not the run. |
| 2 | One work unit per file. | The legacy app's single try/catch let one bad file end a batch. A unit per file gives each file its own `core.LoadLog` row and retry. |
| 3 | **Link** units are keyed per run on `(InfoId, ListRowId, FileName, RunId)`. **Listing** units are permanent, keyed on `(Mode, Source, destination FileName)`. | For Link, the queue (`DateDownloaded IS NULL`) is the record of what's done. A permanent key would silently skip a row an operator reset (review finding, 2026-12-11). Listing sources have no queue, so their key is that record, and a run token would re-download the back catalogue. The destination name is used because SPP republishes `GenMix365.csv` daily at one path. |
| 3a | Something unusable (a vendor name Windows can't hold, a Link queue that can't be read) becomes **one failing unit**, not an enumeration failure. | It gets reported without stopping the source's other files. |
| 3b | The destination directory is checked **before** any vendor login. | `File.Exists` is false on an unreachable share, so every remote file would look new and log in to the vendor once each. |
| 4 | Existing destination files are skipped while enumerating, not inside a unit. | The shares already hold the legacy history (4,625 Wells Fargo files). As units, each would open a LoadLog row on the first run. |
| 5 | Every write goes to a hidden `.partial` subfolder, then a size check (minimum, plus the listing size when known), then a rename, never overwriting. Stale partials are swept after 12 h. HTTP bodies get an idle-read timeout. | The legacy app wrote in place, so a truncated file was "done" forever. A killed run never cleans up, and a leftover beside the real files would match consumers' prefix patterns. |
| 6 | Remote and queue names must be bare file names. | They come from vendors and views, and a `..\` name would escape the share. |
| 7 | Queue rows are stamped after the manifest merge, for Downloaded, AlreadyPresent (`IsNotFound = 0`) and NotFound (`= 1`). | If a stamp fails, the row comes back next run, is found present, and is stamped then. Nothing is fetched twice. |
| 8 | Secrets live in `core.Param` only: flat `SEE_DB` settings for SFTP/FTP, and `{secret:Name}` URL placeholders for Link. | Decision 2026-12-11. The resolver does not recurse, and a placeholder is resolved only in the request, so a secret never reaches a unit, log or manifest row. `RemoveAllLoggers` stops `IHttpClientFactory` logging URIs. |
| 9 | `SEE_DB` is set only for the credentials of enabled sources. | A `SEE_DB` with no row fails the whole loader at startup. A disabled source must not be able to do that. |
| 10 | Each listing source has its own `RunHoursCentral` gate, read from the slot time. On-demand runs bypass it. | This keeps the legacy cadences (Wells Fargo 06/18) under one hourly loader schedule. It is the IHSPointLogic `RunHoursCST` rule. |
| 11 | Browser (Selenium) mode is dropped. | Its only target had moved to Link and the task failed daily (decision 2026-12-11). |
| 12 | FileDownloader has its own copies of the Platts and Argus credentials. | Every loader reads only its own `core.Param` rows (decision 2026-12-11). Rotating either vendor password must update both loaders' rows. |

## Objects

`sql/FileDownloader/` holds these scripts. 001–003 and 999 target Mako, 004 targets
DataLoaderPlatform, and 005 spans both.
- `download.FileDownloader_File` is the manifest, unique on `(SourceName, Mode, FileName)`.
- `download.FileDownloaderFileTvp` is the merge TVP. It must match
  `FileDownloaderFileSink.BuildTable`, and a test parses the SQL to enforce that.
- `download.usp_MergeFileDownloaderFile`, `usp_GetFileDownloaderQueue` and
  `usp_StampFileDownloaderRow`. The last two resolve the configured view/table names with
  `OBJECT_ID`, allow only the `download` and `vendor` schemas, and rebuild the identifier
  with `QUOTENAME`. Row ids travel as parameters.

The legacy objects (`FileDownloader_Info`, the queue views, the document tables,
`usp_Sync_Download_Links`) are untouched.

## Not carried over

The legacy `download.usp_FileDownloader_Info_Error_Log` table is no longer written. Errors go
to `core.LoadLog`, the run's failure email and the watchdog, like every other loader.
