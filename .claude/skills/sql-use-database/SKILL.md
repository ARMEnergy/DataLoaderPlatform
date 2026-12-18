# sql-use-database

Purpose: Guarantee every SQL script states the database it targets, so it cannot
silently create or drop objects in whatever database the connection happens to
be pointing at.

## Trigger
Use before writing or editing ANY `.sql` file — loader scripts, `sql/Core/`,
hotfixes, migrations, comparison scripts, drop scripts, one-off investigation
scripts. No exceptions.

## Rule

Every `.sql` file Claude writes MUST **start with** these two lines. They are
lines 1 and 2 of the file, before the header comment and before anything else:

```sql
USE [DatabaseName];
GO
```

The name goes in square brackets (`USE [Mako];`, `USE [CMEGroup];`,
`USE [DataLoaderPlatform];`). The keyword is `USE`; T-SQL has no `USING` statement.
When editing an existing file whose `USE` is missing, or is not at the top, move it
to line 1.

The database name is written **literally** — there is no templating or token
substitution anywhere in this repo. `USE {{DatabaseName}}` is a placeholder in
this document only; a literal `{{...}}` would fail to parse, and these scripts
are run by hand in SSMS.

## Finding the right database name

Read it from `src/DataLoader.Host/appsettings.json` — never assume it matches the
loader name:

- Loader scripts: `Loaders:<Loader>:ConnectionString` → the `Database=` value.
- `sql/Core/`: `Platform:LoadLogConnectionString` → `DataLoaderPlatform`.

Known traps:
- **CME → `CMEGroup`** (loader name and database name differ).
- Core is **`DataLoaderPlatform`**, not `Core`.

## Placement

Order within the file:

1. `USE [DatabaseName];` + `GO` on lines 1-2.
2. Header comment block (what the script does, which server/database).
3. Everything else.

Exception: a `001_*` schema script that creates its database cannot `USE` it
before it exists. It starts with `USE [master];` + `GO`. Next come the header and
the `IF NOT EXISTS (SELECT 1 FROM sys.databases ...) CREATE DATABASE <Name>;` + `GO`
guard. Then `USE [<Name>];` + `GO`, before anything else. A script that spans
several databases likewise starts with a `USE` and switches explicitly before
each part.

`USE` must be followed by `GO`: it only takes effect for subsequent batches, so
DDL in the same batch still runs against the previous database. Follow the AGSI
posture in `sql/AGSI/001_CreateAgsiSchema.sql`.

## Creating a new loader's database (the user is IT and the DBA)

The user is ARM's IT and the DBA. Don't draft emails or tickets to
it-helpdesk@armenergy.com for databases, schemas, tables, logins or service-account
rights, and don't wait for "IT" to create them. Put everything in the scripts; the user
runs them in SSMS. Claude still never runs them against `ARMH-OPSDB01` (the standing
rule in CLAUDE.md).

So a new loader's `001_*` script creates its own database, schema and loader access, all
re-runnable, before any table:

```sql
USE [master];
GO
-- header comment

IF (DB_ID(N'<Name>') IS NULL)
    BEGIN
        CREATE DATABASE [<Name>];
    END
GO

USE [<Name>];
GO

IF (SCHEMA_ID(N'arm') IS NULL)
    BEGIN
        EXEC (N'CREATE SCHEMA arm');
    END
GO

IF (DATABASE_PRINCIPAL_ID(N'ARM\sqltask_svc') IS NULL)
    BEGIN
        CREATE USER [ARM\sqltask_svc] FOR LOGIN [ARM\sqltask_svc];
    END
GO

IF (ISNULL(IS_ROLEMEMBER(N'db_owner', N'ARM\sqltask_svc'), 0) = 0)
    BEGIN
        ALTER ROLE [db_owner] ADD MEMBER [ARM\sqltask_svc];
    END
GO
```

- `ARM\sqltask_svc` runs every DataLoaderPlatform loader. It is `db_owner` in every
  loader database (checked on AGSI, NUCORE, Criterion, Hyperion and GridStatusIO on
  2026-12-16), so a new database matches that.
- Readers get `db_datareader` per database, and the list differs from one database to
  the next. Grant readers in the script only when the design names them. When a Mako
  view is re-pointed at the new database, the design lists who reads that view, because
  they will need read access to the new database.

## Why this matters here

These scripts are executed manually in SSMS against `ARMH-OPSDB01`, a server that
hosts every loader's database side by side, several of which contain
identically-named objects. `sql/CWG/999_DropCwgObjects.sql` drops `arm.`-prefixed
tables whose `dbo.` twins hold ~95M live rows. A missing `USE` means the script
runs wherever the editor's dropdown was last left — which is how a drop script
aimed at one database lands in another.

## Checks

1. Line 1 is `USE [<Database>];` and line 2 is `GO`. Nothing comes before them,
   not even a comment.
2. The name matches the `Database=` value in the relevant connection string.
3. In a database-creating `001_*` script, line 1 is `USE [master];`, and
   `USE [<Name>];` + `GO` follows the `CREATE DATABASE` guard.
4. A new loader's `001_*` creates the database, the `arm` schema and
   `ARM\sqltask_svc`'s access itself (see "Creating a new loader's database"), and
   nothing in the plan says to ask IT for them.
5. The file still parses — SQL is not compiled by build or test, so parse-check
   with ScriptDom (`TSql160Parser`); there is no `sqlcmd`/`sqlpackage` on this box.

Audit the whole tree with:

```bash
for f in $(find sql -name "*.sql" | sort); do
  head -1 "$f" | tr -d '\r\357\273\277' | grep -qiE "^USE \[[^]]+\];$" || echo "NOT FIRST LINE $f"
done
```

## Output template
- Files written/edited:
- Database targeted (and where the name came from):
- USE present + followed by GO: yes/no
- ScriptDom parse: pass/fail

## Escalation rules
- If the target database cannot be resolved from `appsettings.json`, stop and ask
  — do not guess from the folder name.
- If a script must span databases, say so explicitly and state the `USE` before
  each section rather than relying on three-part names.
