USE [Mako];
GO

/*
    FileDownloader loader - 005 - move Link source 17's API token into core.Param.

    Spans TWO databases, switching explicitly before each part:
        Part 1  [Mako]                read the token out of download.FileDownloader_Info.BaseURL
        Part 2  [DataLoaderPlatform]  store it as core.Param FileDownloader/QuantumToken
        Part 3  [Mako]                replace it in BaseURL with the {{secret:QuantumToken}} placeholder
    The value travels between parts in a #temp table (it survives GO within one session) and is
    never selected, printed or returned. 🔒 PROD write: owner only.

    WHY. Link source 17 (Quantum CI Price Assessments) kept a live API token in plain text as
    the last query parameter of BaseURL. Secrets live in core.Param (decision 2026-12-11).
    The loader's UrlTemplate turns the doubled braces into {secret:QuantumToken} via
    string.Format and substitutes the value only at fetch time, so it never reaches a work
    unit, a log line or download.FileDownloader_File.

    ⚠ ORDER: run this only AFTER the legacy '\ETL Tools\FileDownloader Link' task is disabled.
    The standalone app does not understand the placeholder and would request
    'token={secret:QuantumToken}' literally, failing source 17 until the new loader takes over.

    Verified 2026-12-11 (read-only, value never displayed): 'token=' occurs exactly once in
    BaseURL, it is the LAST parameter, and the 32-character value uses only URL-unreserved
    characters - so the loader's Uri.EscapeDataString at fetch time reproduces it exactly.
    The script re-checks all of that and refuses otherwise.

    Idempotent: if BaseURL already carries the placeholder, Parts 1 and 3 do nothing and Part
    2 leaves the existing core.Param row alone.
*/

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

-- ------------------------------------------------------------------- Part 1 [Mako]
DROP TABLE IF EXISTS #QuantumToken;
CREATE TABLE #QuantumToken (Token NVARCHAR(4000) COLLATE DATABASE_DEFAULT NULL, AlreadyMoved BIT NOT NULL);

DECLARE @BaseUrl NVARCHAR(MAX);

SELECT @BaseUrl = BaseURL
    FROM download.FileDownloader_Info
    WHERE Id = 17
      AND Name = 'Quantum CI Price Assessments';

IF (@BaseUrl IS NULL)
    BEGIN
        THROW 51101, N'005: download.FileDownloader_Info Id 17 is not ''Quantum CI Price Assessments''. Nothing changed.', 1;
    END

IF (@BaseUrl LIKE N'%token={{secret:QuantumToken}}%')
    BEGIN
        INSERT #QuantumToken (Token, AlreadyMoved)
            VALUES (NULL, 1);
    END
ELSE
    BEGIN
        DECLARE @At INT = CHARINDEX(N'token=', @BaseUrl);
        DECLARE @Token NVARCHAR(4000) = SUBSTRING(@BaseUrl, @At + 6, 4000);

        IF (@At = 0 OR CHARINDEX(N'token=', @BaseUrl, @At + 1) > 0)
            BEGIN
                THROW 51102, N'005: BaseURL must contain ''token='' exactly once. Nothing changed.', 1;
            END

        IF (CHARINDEX(N'&', @Token) > 0)
            BEGIN
                THROW 51103, N'005: token= is no longer the last BaseURL parameter; this script assumes it is. Nothing changed.', 1;
            END

        IF (LEN(@Token) < 8 OR @Token LIKE N'%[^A-Za-z0-9._~-]%' COLLATE Latin1_General_BIN2)
            BEGIN
                THROW 51104, N'005: token is blank, short, or has characters that would be re-encoded at fetch time. Nothing changed.', 1;
            END

        INSERT #QuantumToken (Token, AlreadyMoved)
            VALUES (@Token, 0);
    END
GO

-- ------------------------------------------------------- Part 2 [DataLoaderPlatform]
USE [DataLoaderPlatform];
GO

SET XACT_ABORT ON;

IF (EXISTS (
        SELECT 1
            FROM #QuantumToken
            WHERE AlreadyMoved = 0
    ))
    BEGIN
        MERGE core.Param AS target
        USING (
                SELECT LoaderName = 'FileDownloader', ParamName = 'QuantumToken', [Value] = Token
                    FROM #QuantumToken
              ) AS source
            ON  target.LoaderName = source.LoaderName
            AND target.ParamName  = source.ParamName
        WHEN MATCHED AND target.[Value] COLLATE Latin1_General_BIN2 <> source.[Value] COLLATE Latin1_General_BIN2 THEN
            UPDATE SET target.[Value] = source.[Value],
                       target.ModifiedAtUtc = SYSUTCDATETIME()
        WHEN NOT MATCHED BY TARGET THEN
            INSERT (DateCreated, LoaderName, ParamName, [Value], ModifiedAtUtc)
            VALUES (GETDATE(), source.LoaderName, source.ParamName, source.[Value], SYSUTCDATETIME());
    END

IF (NOT EXISTS (
        SELECT 1
            FROM core.Param
            WHERE LoaderName = 'FileDownloader'
              AND ParamName = 'QuantumToken'
    ))
    BEGIN
        THROW 51105, N'005: core.Param FileDownloader/QuantumToken is missing after Part 2; BaseURL NOT changed.', 1;
    END
GO

-- ------------------------------------------------------------------- Part 3 [Mako]
USE [Mako];
GO

SET XACT_ABORT ON;

/*
    ⚠ SSMS carries on to the next batch after an error. So Part 3 does NOT trust that Part 2
    succeeded: it rewrites BaseURL only when core.Param provably holds the IDENTICAL token
    (binary compare, read directly - the one three-part name in this script, deliberately).
    If Part 2 failed, nothing here matches and the token stays in BaseURL.
*/
IF (EXISTS (
        SELECT 1
            FROM #QuantumToken
            WHERE AlreadyMoved = 0
    ))
    BEGIN
        UPDATE i
            SET BaseURL = LEFT(i.BaseURL, CHARINDEX(N'token=', i.BaseURL) + 5) + N'{{secret:QuantumToken}}'
            FROM download.FileDownloader_Info AS i
                CROSS JOIN #QuantumToken AS t
            WHERE i.Id = 17
              AND i.BaseURL NOT LIKE N'%{{secret:QuantumToken}}%'
              AND SUBSTRING(i.BaseURL, CHARINDEX(N'token=', i.BaseURL) + 6, 4000) COLLATE Latin1_General_BIN2
                  = t.Token COLLATE Latin1_General_BIN2
              AND EXISTS (
                    SELECT 1
                        FROM DataLoaderPlatform.core.Param AS p
                        WHERE p.LoaderName = 'FileDownloader'
                          AND p.ParamName = 'QuantumToken'
                          AND p.[Value] COLLATE Latin1_General_BIN2 = t.Token COLLATE Latin1_General_BIN2
                  );

        IF (@@ROWCOUNT <> 1)
            BEGIN
                THROW 51106, N'005: BaseURL NOT changed - core.Param does not hold the identical token (did Part 2 fail?). The token is still in BaseURL.', 1;
            END
    END
GO

-- Verification: shape only, never the value.
SELECT Id, Name,
    HasPlaceholder = CASE WHEN BaseURL LIKE N'%token={{secret:QuantumToken}}' THEN 1 ELSE 0 END
    FROM download.FileDownloader_Info
    WHERE Id = 17;

DROP TABLE IF EXISTS #QuantumToken;
GO
