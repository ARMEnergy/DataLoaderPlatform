# sql-formatting

Purpose: Every `.sql` file Claude writes or edits follows the owner's house layout for
`IF`/`ELSE` blocks and `SELECT` statements.

## Trigger
Use whenever you write or edit ANY `.sql` file: loader scripts, `sql/Core/`, hotfixes
(including Mako procs under `sql/<Loader>/hotfixes/`), migrations, checks, and one-off
scripts. Apply it together with `sql-use-database`.

One indent level is **4 spaces**, matching the examples the owner gave.

## Rule 1: IF / ELSE

- The condition is **always in parentheses**: `IF (@x = 1)`, `IF (EXISTS (...))`,
  `IF (OBJECT_ID(N'dbo.T', N'U') IS NULL)`.
- The body is **always wrapped in BEGIN/END**, even when it is a single statement.
- `BEGIN` and `END` sit **one level deeper than the `IF`**. The statements inside sit
  one level deeper than `BEGIN`.
- `ELSE` lines up with its `IF`, and its `BEGIN`/`END` follow the same rule. For
  `ELSE IF (...)`, put both words on the `ELSE` line.

```sql
IF (@FullRefresh = 1)
    BEGIN
        TRUNCATE TABLE CDW.ICE_Gas_Forwards_V2;
    END
ELSE
    BEGIN
        DELETE FROM CDW.ICE_Gas_Forwards_V2
            WHERE TradeDate IS NULL;
    END
```

Not allowed: `IF @x = 1 SET @y = 2;`, an `IF` without parentheses, a `BEGIN` on the same
line as the `IF`, or a `BEGIN` at the same indent as the `IF`.

## Rule 2: SELECT

- The select list starts on the `SELECT` line. When it has several long expressions,
  each further column goes on its own line, one level deeper than `SELECT`.
- `FROM`, `WHERE`, `GROUP BY`, `HAVING` and `ORDER BY` each start a new line, **one
  level deeper than `SELECT`**.
- `JOIN` / `CROSS APPLY` / `OUTER APPLY` lines go one level deeper than `FROM`.
- `INTO #t` (for `SELECT ... INTO`) is one level deeper than `SELECT`, before `FROM`.
- The same layout applies to `SELECT @var = ...`, to `INSERT ... SELECT`, to CTE bodies,
  and to subqueries (inside `IN (...)`, `EXISTS (...)`, derived tables, `APPLY`).
  A subquery gets its own lines and is never squeezed onto one line.
  - The only exception is a select with no `FROM`, such as `USING (SELECT @a AS A, @b AS B) AS s`
    in a MERGE. It can stay on one line.
- `UPDATE ... SET` and `DELETE` follow the same idea: `SET`, `FROM` and `WHERE` go one
  level deeper than the statement keyword.

```sql
SELECT MIN(trade_date)
    FROM vendor.ice_raw_settles
    WHERE contract = 'H';

SELECT I.trade_date, I.strip, I.settlement_price AS henry_price
    INTO #henry
    FROM vendor.ice_raw_settles I
        JOIN CDW.ICE_Contracts C ON I.contract = C.Contract AND C.Vendor = 'ICE'
    WHERE I.contract = 'H'
      AND I.strip IN (
            SELECT DISTINCT strip
                FROM #base
                WHERE contract <> 'H'
          );
```

Not allowed: `SELECT @x = MAX(a) FROM t WHERE b = 1;` on one line, or `FROM` at the same
indent as `SELECT`.

## Scope
- New files: follow the rules throughout.
- Editing an existing file: reformat what you write or change. Reformat the rest of the
  file only when the owner asks, so diffs of production-captured procs stay reviewable.
- Code copied verbatim from production (`sys.sql_modules`) to stay byte-comparable
  keeps its original layout. Say so in the header.

## Checks
1. Every `IF` has a parenthesised condition and an indented `BEGIN`/`END` body.
2. No single-line `SELECT ... FROM ...` remains, apart from the no-`FROM` exception.
3. The file still parses: `.\scripts\Test-SqlParses.ps1 -Path <folder>`.
