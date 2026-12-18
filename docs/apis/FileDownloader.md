# FileDownloader — sources and vendor behaviours

FileDownloader is the DataLoaderPlatform port of the standalone `etl-tools/FileDownloader`
console app (GitLab `arm-energy/armfin/etl-tools`). It is a **fetcher**: its product is
files on the AssetRisk shares, which `ExcelParser` and `API_Loader` pick up. The SQL rows it
writes are a manifest of what it fetched, not file contents.

Everything below was observed live on 2026-12-11 (read-only: listings, and fetches into a
local temp folder).

## 1. What the legacy app actually ran

The GitLab source is **not** what runs. Read from `ARMH-OPSDB01` Task Scheduler on 2026-12-11:

| Legacy task (`\ETL Tools\`) | Schedule | State | Port |
|---|---|---|---|
| `FileDownloader Link` | hourly :47, plus every 10 min 12:37–13:07 | live; runs `sqlcmd exec download.usp_Sync_Download_Links` first | **Link** pipeline, same cadence |
| `FileDownloader SFTP` | 06:25 and 18:25 | live, Wells Fargo lands daily. The deployed binary is newer than GitLab, which has Wells Fargo commented out. | **WellsFargo** + **Platts PipelineFlows** listing sources |
| `FileDownloader FTP` | every 2h 07:25–13:25 | **disabled since 2026-07**; the SPP folders have been dead since 2025-11 | SPP ×3 + Argus, ported but **shipped disabled** |
| `FileDownloader Click` | daily 06:00 | **fails every day** (0xE0434352). Alliance moved to Link source 19. | **not ported** (decision 2026-12-11) |

## 2. Link mode (HTTP)

Data-driven from Mako's `download` schema, which the port does not change:
`download.FileDownloader_Info` (one row per source: `BaseURL` is a `string.Format` template,
`ListTable` names a queue view, `UpdateTable` the table to stamp), the
`download.v_*_Not_Downloaded` queue views (`Id`, `Value`, `FileName`), and
`download.usp_Sync_Download_Links`, which tops up the date-driven queues.

18 active sources (ids 1–19, no 6). On 2026-12-11 every queue was drained except ERCOT. A probe
of each URL found **16 of 17 probed sources serving real documents** (GasQuest needs a real
document id and was not probed).

Behaviours that are silent if you get them wrong:

- **Missing documents are not always a 404.** Vector PDF answers a missing file with HTTP 200
  and a page containing `File not found`. NW Natural redirects (302) to
  `sitecore/service/notfound.aspx`, which answers **HTTP 404** with `Document Not Found`. The
  legacy app read the body before the status, so both were stamped `IsNotFound` and never
  retried. The port keeps that rule. A configured marker counts on an error status too, and
  only bodies under `NotFoundBodyMaxBytes` (256 KB) are searched, so a real document is never
  mistaken for an error page.
- **GasQuest refuses a bare GET.** It needs browser-like `User-Agent`, `Accept`, `Referer` and
  `Accept-Language` headers (`LinkSources:"GasQuest Gulf South":Headers`).
- **Quantum CI (source 17) authenticated with a token in `BaseURL`.** The token was a plain-text
  query parameter (32 chars, URL-unreserved, the last parameter). `sql/FileDownloader/005` moves
  it to `core.Param` FileDownloader/QuantumToken and rewrites `BaseURL` to
  `…&token={{secret:QuantumToken}}`. `string.Format` halves the braces, and the loader
  substitutes the value at fetch time only.
- **ERCOT returns 503 intermittently.** That was 14 errors in 30 days in the legacy error log.
  The shared retry policy absorbs it.
- `ListTable` values resolve to **two schemas**: `download` and `vendor` (ERCOT and GasQuest).
  Only 15 of 17 queue views have `DateDownloaded`, which is why the queue proc selects
  just `Id`, `Value`, `FileName`.

## 3. SFTP sources

**WellsFargo:** `axst.wellsfargo.com:10022`, key authentication (an OpenSSH key, 2,622 bytes),
directory `/RECEIVE/412308_DATO1`. The server keeps a rolling window (144 files on
2026-12-11), while the share holds 4,625. Every file the server lists is already on the
share, so the first run fetches nothing. Sample fetches were byte-identical to the legacy
copies, and listing sizes matched exactly.

**Platts PipelineFlows:** `sftp.platts.com`, the same account as the Platts loader,
`/North American Natural Gas/History/<year>/<Month>/Pipeline Flows.csv`, saved as
`Pipeline Flows_<year>_<Month>.csv`.
- ⚠ **History reaches back to 2005, but the legacy app hardcoded 2014 onward.** A bare `*`
  found 108 extra month files of 200–500 MB (about 40 GB) that the share has never held.
  `WildcardFilters` keeps the 2014 floor. With it, the remote count is 154, exactly the 154
  on the share.
- ⚠ **Files are large.** One month is up to 2.6 GB. A 1.56 GB month took 432 s from a desk
  PC, so `WorkUnitTimeoutSeconds` is 2700.

## 4. FTP sources (shipped disabled)

**SPP** (`pubftp-mte.itespp.org`) is anonymous FTP, where the "password" is a contact
e-mail by convention. It has three sources:
- `GEN_MIX/GenMix365.csv` is republished in place daily, so it is saved as
  `GenMix365_<yyyyMMdd>.csv`.
- `Hourly_Gen_Cap_by_Fuel_Type/{yyyy}/{MM}/HRLY-GEN-CAP-BY-FUEL-TYPE*`.
- `HourlyLoad/{yyyy}/DAILY_HOURLY_LOAD*`.

The legacy app slept 10 s between downloads, and `DelayBetweenTransfersMs` keeps that.

**Argus** (`ftp.argusmedia.com`) uses the Argus loader's account, directory `/FWDNGIV`,
files `^\d.*NatgasImpliedVolatility\.csv$`. Its server returns names as
`ftpFiles\DATA\FWDNGIV\<file>`; only the last path segment is kept.
