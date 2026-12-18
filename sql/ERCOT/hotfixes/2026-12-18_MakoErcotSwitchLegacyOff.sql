USE [Mako];
GO

-- =====================================================================================
-- ERCOT - Mako: SWITCH 1 of 2 - retire the legacy relay, UPSTREAM FIRST, in three stages
-- (design §10 step 8.1-8.3; rollback §9.7)
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- ORDER (§10)      Step 8, one evening after 18:00 CT (after the DAM and the 18:07 run; ER15). Run THIS
--                  script repeatedly; each run does at most ONE stage and says what is left:
--                    run 1  stage 1 (8.1): vendor.API_Info 12, 13, 14, 22, 27, 28, 29, 30, 32, 42, 44 -> 0;
--                           no new MIS document enters vendor.ERCOT_Documents_Info;
--                    run 2  after the next FileDownloader Link pass (:47) - stage 2 (8.2):
--                           download.FileDownloader_Info Id 1 -> 0, only once the ERCOT queue
--                           download.v_ERCOT_Documents_Info_Not_Downloaded is empty;
--                    run 3  after ExcelParser's next pass - stage 3 (8.3): vendor.ExcelParser_Info 7, 8,
--                           9, 41, 43 -> 0, only once none of them has a vendor.ExcelParser_Info_Log row
--                           with IsComplete = 1 AND IsProcessed = 0.
--                  A stage that changed rows ends the run: the next stage's condition only means
--                  something after the legacy relay has run since (an API_Loader tick or a download
--                  in flight at the moment of the change).
--                  Then (8.4-8.6): the final EH3a pass and the final EH5a pass (@TailReportIds = 0,
--                  @Recheck = 1), EH3b 2026-12-17_MakoErcotForecastSwap.sql, EH5b
--                  2026-12-17_MakoErcotScedSwap.sql, EH6 sql/ERCOT/005, 006, 007, EH7
--                  2026-12-17_MakoErcotViews.sql, then 2026-12-18_MakoErcotSwitchDlpOn.sql.
--                  Before it: EH1 2026-12-17_MakoErcotSmallTables.sql, EH2 2026-12-17_MakoErcotDamSpp.sql,
--                  EH4 2026-12-17_MakoErcotDamLmp.sql (each in the quiet window 00:15-04:15 CT), and the
--                  EH3a 2026-12-17_MakoErcotForecastBuild.sql / EH5a 2026-12-17_MakoErcotScedBuild.sql
--                  populates (off-hours, may span nights).
-- WHAT IT CHANGES  Per stage, ONE transaction, only the rows of that stage still active. Nothing else.
--                  Prints all seventeen rows before -> after and what is left.
-- GUARD            Refuses, changing nothing, if:
--                    * a transaction is already open in this session (the DBA's; left alone);
--                    * a row is missing or not the expected one (an Id re-used): API_Info and ExcelParser
--                      rows by Id AND Name; FileDownloader_Info Id 1 by Id AND Name 'ERCOT Documents'
--                      (read on 2026-12-18; ListTable download.v_ERCOT_Documents_Info_Not_Downloaded);
--                    * the relay was changed out of order: FileDownloader source 1 inactive while an
--                      API_Info row is active, or an ExcelParser row inactive while the API_Info row
--                      that feeds it (12 -> 7, 13 -> 8, 14 -> 9, 42 -> 41, 44 -> 43) is active;
--                    * stage 1 only - a hotfix that must precede the stop has not completed:
--                        EH1  marker DLP_ERCOT_EH1 on the ASL, fuel-mix, both hub/zone and both correction
--                             tables; EH2 DLP_ERCOT_EH2 on vendor.ERCOT_DAM_Settlement_Point_Prices; EH4
--                             DLP_ERCOT_EH4 on vendor.ERCOT_DAM_Hourly_LMPs;
--                        EH3a each ercot.<forecast>_New carries DLP_ERCOT_EH3a (a run reconciled every
--                             posted month), or the table is already swapped (DLP_ERCOT_EH3b);
--                        EH5a vendor.ERCOT_LMPSROSNODENP_New and its _Build log exist and the legacy rows
--                             not built yet (ReportId above the log's top) are at most @MaxUnbuiltScedRows -
--                             the final pass (8.4) copies them - or the table is already swapped
--                             (DLP_ERCOT_EH5b). EH5a sets its own marker only on that final pass, after
--                             this stage, so the marker cannot be required here.
--                  A stage whose condition is not met yet (queue not empty, log rows pending) is NOT an
--                  error: the script says "re-run" and changes nothing.
-- RE-RUNNABLE      Yes. With all seventeen rows inactive it changes nothing and reports them.
-- REVERT           2026-12-18_MakoErcotSwitchBack.sql (per step, steps first, then the relay downstream
--                  first: ExcelParser -> FileDownloader -> API_Info).
-- =====================================================================================

SET IMPLICIT_TRANSACTIONS OFF;
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

-- ⚠ SETTING (stage 1): how many legacy SCED rows EH5a may still have to copy in its final pass.
-- ~310k rows a day (§13a item 8): 3,000,000 is about ten days.
DECLARE @MaxUnbuiltScedRows BIGINT = 3000000;

DECLARE @Problems  NVARCHAR(4000) = N'',
        @Bad       NVARCHAR(MAX),
        @ApiActive INT,
        @FdActive  INT,
        @EpActive  INT,
        @Stage     TINYINT,
        @Ready     BIT            = 0,
        @Waiting   NVARCHAR(1000),
        @Done      NVARCHAR(1000),
        @Changed   INT,
        @Expected  INT,
        @BuiltTo   INT,
        @Unbuilt   BIGINT,
        @Queued    INT,
        @Pending   INT,
        @LastDoc   NVARCHAR(30),
        @LastParse NVARCHAR(30),
        @Refused   BIT            = 0,
        @Report    NVARCHAR(MAX),
        @Msg       NVARCHAR(2048);

-- The legacy relay (verified 2026-12-18: all IsActive = 1). ExcelParser names: docs/apis/ERCOT.md §6.2.
DROP TABLE IF EXISTS #ErcotLegacy;

CREATE TABLE #ErcotLegacy
(
    Kind      VARCHAR(3)    COLLATE DATABASE_DEFAULT NOT NULL,   -- API vendor.API_Info, FD download.FileDownloader_Info, EP vendor.ExcelParser_Info
    Id        INT           NOT NULL,
    Name      NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,       -- expected; NULL for FD (guarded by "ERCOT")
    FeedApiId INT           NULL,                                -- EP: the API_Info row whose documents it parses
    Stage     TINYINT       NOT NULL,
    Found     BIT           NOT NULL,
    FoundName NVARCHAR(200) COLLATE DATABASE_DEFAULT NULL,
    NameOk    BIT           NOT NULL,
    WasActive BIT           NULL,
    NowActive BIT           NULL,
    PRIMARY KEY (Kind, Id)
);

INSERT INTO #ErcotLegacy (Kind, Id, Name, FeedApiId, Stage, Found, NameOk)
    VALUES ('API', 12, N'ERCOT Historical RTM Load Zone and Hub Prices', NULL, 1, 0, 0),
           ('API', 13, N'ERCOT Historical DAM Load Zone and Hub Prices', NULL, 1, 0, 0),
           ('API', 14, N'ERCOT DAM Settlement Point Prices',             NULL, 1, 0, 0),
           ('API', 22, N'ERCOT Actual System Load by Forecast Zone',     NULL, 1, 0, 0),
           ('API', 27, N'ERCOT LF By Model & Study Area',                NULL, 1, 0, 0),
           ('API', 28, N'ERCOT LF By Model & Weather Zone',              NULL, 1, 0, 0),
           ('API', 29, N'ERCOT WPP Hourly Actual Forcast Geo',           NULL, 1, 0, 0),
           ('API', 30, N'ERCOT SPP Hourly Actual Forcast Geo',           NULL, 1, 0, 0),
           ('API', 32, N'ERCOT Fuel Mix',                                NULL, 1, 0, 0),
           ('API', 42, N'ERCOT DAM Hourly LMPs',                         NULL, 1, 0, 0),
           ('API', 44, N'ERCOT LMPSROSNODENP',                           NULL, 1, 0, 0),
           ('FD',  1,  N'ERCOT Documents',                                NULL, 2, 0, 0),
           ('EP',  7,  N'Historical RTM Load Zone and Hub Prices',       12,   3, 0, 0),
           ('EP',  8,  N'Historical DAM Load Zone and Hub Prices',       13,   3, 0, 0),
           ('EP',  9,  N'DAM Settlement Point Prices',                   14,   3, 0, 0),
           ('EP',  41, N'DAM Hourly LMPs',                               42,   3, 0, 0),
           ('EP',  43, N'ERCOT LMPSROSNODENP',                           44,   3, 0, 0);

-- -------------------------------------------------------------------------------------
-- Guards (read-only).
-- -------------------------------------------------------------------------------------
-- A transaction already open in this session is the DBA's (this script opens its own only after
-- every guard passed). It would swallow the COMMIT below, so refuse and leave it alone.
IF (@@TRANCOUNT > 0)
    BEGIN
        SET @Problems += CONCAT(N' A transaction is already open in this session (@@TRANCOUNT ', @@TRANCOUNT,
                                N'); commit or roll it back yourself, then re-run.');
    END

-- A NULL IsActive is inactive to the legacy apps (they read IsActive = 1), so it counts as 0 here.
UPDATE l
    SET l.Found = 1,
        l.FoundName = CONVERT(NVARCHAR(200), a.Name),
        l.WasActive = ISNULL(a.IsActive, 0)
    FROM #ErcotLegacy AS l
        JOIN vendor.API_Info AS a
            ON a.Id = l.Id
    WHERE l.Kind = 'API';

UPDATE l
    SET l.Found = 1,
        l.FoundName = CONVERT(NVARCHAR(200), f.Name),
        l.NameOk = CASE WHEN f.Name = N'ERCOT Documents' THEN 1 ELSE 0 END,
        l.WasActive = ISNULL(f.IsActive, 0)
    FROM #ErcotLegacy AS l
        JOIN download.FileDownloader_Info AS f
            ON f.Id = l.Id
    WHERE l.Kind = 'FD';

-- ExcelParser through dynamic SQL: its Name column is taken from the API doc, not the live catalog.
IF (OBJECT_ID(N'vendor.ExcelParser_Info', N'U') IS NULL
    OR COL_LENGTH(N'vendor.ExcelParser_Info', N'Name') IS NULL
    OR COL_LENGTH(N'vendor.ExcelParser_Info', N'IsActive') IS NULL)
    BEGIN
        SET @Problems += N' vendor.ExcelParser_Info or its Name / IsActive column is missing: the ExcelParser rows cannot be guarded.';
    END
ELSE
    BEGIN
        EXEC sp_executesql
            N'UPDATE l
                  SET l.Found = 1,
                      l.FoundName = CONVERT(NVARCHAR(200), e.Name),
                      l.WasActive = ISNULL(e.IsActive, 0)
                  FROM #ErcotLegacy AS l
                      JOIN vendor.ExcelParser_Info AS e
                          ON e.Id = l.Id
                  WHERE l.Kind = ''EP'';';
    END

UPDATE #ErcotLegacy
    SET NameOk = 1
    WHERE Kind IN ('API', 'EP')
      AND Found = 1
      AND FoundName = Name;

SELECT @Bad = STRING_AGG(CAST(CONCAT(l.Kind, N' ', l.Id,
                                     CASE
                                         WHEN l.Found = 0 THEN N' (no row)'
                                         WHEN l.Kind = 'FD' THEN CONCAT(N' (''', l.FoundName, N''': neither its Name, ListTable nor UpdateTable mentions ERCOT)')
                                         ELSE CONCAT(N' (expected ''', l.Name, N''', found ''', l.FoundName, N''')')
                                     END) AS NVARCHAR(MAX)), N'; ')
    FROM #ErcotLegacy AS l
    WHERE l.NameOk = 0;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Legacy row missing or not the expected one (an Id re-used?): ', LEFT(@Bad, 1500), N'.');
    END

SELECT @ApiActive = SUM(CASE WHEN l.Kind = 'API' AND l.WasActive = 1 THEN 1 ELSE 0 END),
       @FdActive = SUM(CASE WHEN l.Kind = 'FD' AND l.WasActive = 1 THEN 1 ELSE 0 END),
       @EpActive = SUM(CASE WHEN l.Kind = 'EP' AND l.WasActive = 1 THEN 1 ELSE 0 END)
    FROM #ErcotLegacy AS l;

-- Out of order: something downstream is off while what feeds it is on.
IF (@FdActive = 0 AND @ApiActive > 0)
    BEGIN
        SET @Problems += N' FileDownloader source 1 is inactive while API_Info rows are active (documents would queue with nobody to download them): the relay was changed out of order; inspect it (SwitchBack restores it downstream first).';
    END

SET @Bad = NULL;

SELECT @Bad = STRING_AGG(CONCAT(N'ExcelParser ', e.Id, N' (fed by API_Info ', a.Id, N')'), N', ')
    FROM #ErcotLegacy AS e
        JOIN #ErcotLegacy AS a
            ON  a.Kind = 'API'
            AND a.Id = e.FeedApiId
    WHERE e.Kind = 'EP'
      AND e.WasActive = 0
      AND a.WasActive = 1;

IF (@Bad IS NOT NULL)
    BEGIN
        SET @Problems += CONCAT(N' Inactive while the API_Info row that feeds it is active (files would be downloaded with nothing to parse them): ', @Bad,
                                N'. The relay was changed out of order; inspect it.');
    END

SET @Stage = CASE
                 WHEN @ApiActive > 0 THEN 1
                 WHEN @FdActive > 0 THEN 2
                 WHEN @EpActive > 0 THEN 3
                 ELSE 0
             END;

-- -------------------------------------------------------------------------------------
-- The pending stage's condition (read-only).
-- -------------------------------------------------------------------------------------
IF (@Problems = N'' AND @Stage = 1)
    BEGIN
        -- EH1, EH2, EH4: their markers.
        SELECT @Bad = STRING_AGG(CONCAT(m.Hotfix, N': ', m.TableName, N' (', m.Marker, N')'), N'; ')
            FROM (
                VALUES (N'EH1 2026-12-17_MakoErcotSmallTables.sql', N'ercot.Actual_System_Load_by_Forecast_Zone', N'DLP_ERCOT_EH1'),
                       (N'EH1 2026-12-17_MakoErcotSmallTables.sql', N'ercot.Fuel_Mix',                            N'DLP_ERCOT_EH1'),
                       (N'EH1 2026-12-17_MakoErcotSmallTables.sql', N'vendor.ERCOT_DAM_Load_Zone_Hub_Prices',     N'DLP_ERCOT_EH1'),
                       (N'EH1 2026-12-17_MakoErcotSmallTables.sql', N'vendor.ERCOT_RTM_Load_Zone_Hub_Prices',     N'DLP_ERCOT_EH1'),
                       (N'EH1 2026-12-17_MakoErcotSmallTables.sql', N'vendor.ERCOT_Price_Corrections',            N'DLP_ERCOT_EH1'),
                       (N'EH1 2026-12-17_MakoErcotSmallTables.sql', N'vendor.ERCOT_SCED_Price_Corrections',       N'DLP_ERCOT_EH1'),
                       (N'EH2 2026-12-17_MakoErcotDamSpp.sql',      N'vendor.ERCOT_DAM_Settlement_Point_Prices',  N'DLP_ERCOT_EH2'),
                       (N'EH4 2026-12-17_MakoErcotDamLmp.sql',      N'vendor.ERCOT_DAM_Hourly_LMPs',              N'DLP_ERCOT_EH4')
            ) AS m (Hotfix, TableName, Marker)
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM sys.extended_properties AS ep
                        WHERE ep.class = 1
                          AND ep.major_id = OBJECT_ID(m.TableName)
                          AND ep.minor_id = 0
                          AND ep.name = m.Marker
                  );

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' Not completed yet (run the named hotfix first): ', @Bad, N'.');
            END

        -- EH3a: every forecast _New reconciled at least once (or the table is already swapped).
        SET @Bad = NULL;

        SELECT @Bad = STRING_AGG(CONCAT(N'ercot.', t.TableName, N'_New'), N', ')
            FROM (
                VALUES (N'LF_By_Model_Study_Area'), (N'LF_By_Model_Weather_Zone'), (N'WPP_Hourly_Actual_Forecast_Geo'), (N'SPP_Hourly_Actual_Forecast_Geo')
            ) AS t (TableName)
            WHERE NOT EXISTS (
                    SELECT 1
                        FROM sys.extended_properties AS ep
                        WHERE ep.class = 1
                          AND ep.minor_id = 0
                          AND (   (ep.major_id = OBJECT_ID(N'ercot.' + t.TableName + N'_New', N'U') AND ep.name = N'DLP_ERCOT_EH3a')
                               OR (ep.major_id = OBJECT_ID(N'ercot.' + t.TableName, N'U') AND ep.name = N'DLP_ERCOT_EH3b'))
                  );

        IF (@Bad IS NOT NULL)
            BEGIN
                SET @Problems += CONCAT(N' EH3a 2026-12-17_MakoErcotForecastBuild.sql has not reconciled every posted month yet (no DLP_ERCOT_EH3a) of: ', @Bad,
                                        N'; re-run it until each table prints "every posted month reconciles".');
            END

        -- EH5a: the SCED build exists and only a bounded tail is left for its final pass.
        IF (EXISTS (
                SELECT 1
                    FROM sys.extended_properties AS ep
                    WHERE ep.class = 1
                      AND ep.major_id = OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP', N'U')
                      AND ep.minor_id = 0
                      AND ep.name = N'DLP_ERCOT_EH5b'
            ))
            BEGIN
                PRINT N'ERCOT SwitchLegacyOff: vendor.ERCOT_LMPSROSNODENP is already swapped (DLP_ERCOT_EH5b); EH5a needs no check.';
            END
        ELSE IF (OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_New', N'U') IS NULL
                 OR OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_Build', N'U') IS NULL)
            BEGIN
                SET @Problems += N' EH5a 2026-12-17_MakoErcotScedBuild.sql has not built vendor.ERCOT_LMPSROSNODENP_New yet (no _New or no _Build log).';
            END
        ELSE
            BEGIN
                EXEC sp_executesql
                    N'SELECT @top = MAX(b.ReportIdTo)
                          FROM vendor.ERCOT_LMPSROSNODENP_Build AS b;',
                    N'@top INT OUTPUT',
                    @top = @BuiltTo OUTPUT;

                IF (@BuiltTo IS NULL)
                    BEGIN
                        SET @Problems += N' EH5a has built no ReportId chunk yet (vendor.ERCOT_LMPSROSNODENP_Build is empty).';
                    END
                ELSE
                    BEGIN
                        -- A range seek: the legacy table's clustered key leads on ReportId.
                        EXEC sp_executesql
                            N'SELECT @n = COUNT_BIG(*)
                                  FROM vendor.ERCOT_LMPSROSNODENP AS l
                                  WHERE l.ReportId > @top;',
                            N'@top INT, @n BIGINT OUTPUT',
                            @top = @BuiltTo,
                            @n = @Unbuilt OUTPUT;

                        PRINT CONCAT(N'ERCOT SwitchLegacyOff: EH5a has built up to ReportId ', @BuiltTo, N'; ', @Unbuilt,
                                     N' legacy SCED row(s) above it are left for its final pass (at most ', @MaxUnbuiltScedRows, N' allowed).');

                        IF (@Unbuilt > @MaxUnbuiltScedRows)
                            BEGIN
                                SET @Problems += CONCAT(N' EH5a is too far behind: ', @Unbuilt, N' legacy SCED row(s) are not built yet (more than @MaxUnbuiltScedRows = ',
                                                        @MaxUnbuiltScedRows, N'); run EH5a again first, so the final pass at step 8.4 stays short.');
                            END
                    END
            END
    END
ELSE IF (@Problems = N'' AND @Stage = 2)
    BEGIN
        IF (OBJECT_ID(N'download.v_ERCOT_Documents_Info_Not_Downloaded') IS NULL)
            BEGIN
                SET @Problems += N' The ERCOT download queue download.v_ERCOT_Documents_Info_Not_Downloaded does not exist: cannot confirm it is drained.';
            END
        ELSE
            BEGIN
                EXEC sp_executesql
                    N'SELECT @n = COUNT(*)
                          FROM download.v_ERCOT_Documents_Info_Not_Downloaded;',
                    N'@n INT OUTPUT',
                    @n = @Queued OUTPUT;

                IF (@Queued = 0)
                    BEGIN
                        SET @Ready = 1;
                    END
                ELSE
                    BEGIN
                        SET @Waiting = CONCAT(N'stage 2 waits: ', @Queued, N' document(s) still queued in download.v_ERCOT_Documents_Info_Not_Downloaded. ',
                                              N'Re-run after the next :47 FileDownloader pass.');
                    END
            END
    END
ELSE IF (@Problems = N'' AND @Stage = 3)
    BEGIN
        IF (OBJECT_ID(N'vendor.ExcelParser_Info_Log', N'U') IS NULL
            OR COL_LENGTH(N'vendor.ExcelParser_Info_Log', N'ExcelParser_Id') IS NULL
            OR COL_LENGTH(N'vendor.ExcelParser_Info_Log', N'IsComplete') IS NULL
            OR COL_LENGTH(N'vendor.ExcelParser_Info_Log', N'IsProcessed') IS NULL)
            BEGIN
                SET @Problems += N' vendor.ExcelParser_Info_Log or its ExcelParser_Id / IsComplete / IsProcessed column is missing: cannot confirm ExcelParser has finished.';
            END
        ELSE
            BEGIN
                -- Only the parsers still to be switched off: an inactive one will never process a row.
                EXEC sp_executesql
                    N'SELECT @n = COUNT(*)
                          FROM vendor.ExcelParser_Info_Log AS g
                              JOIN #ErcotLegacy AS l
                                  ON  l.Kind = ''EP''
                                  AND l.Id = g.ExcelParser_Id
                                  AND l.WasActive = 1
                          WHERE g.IsComplete = 1
                            AND g.IsProcessed = 0;',
                    N'@n INT OUTPUT',
                    @n = @Pending OUTPUT;

                -- For information: the newest ERCOT download against the newest parse.
                IF (COL_LENGTH(N'vendor.ERCOT_Documents_Info', N'DateDownloaded') IS NOT NULL)
                    BEGIN
                        EXEC sp_executesql
                            N'SELECT @d = CONVERT(NVARCHAR(30), MAX(d.DateDownloaded), 120)
                                  FROM vendor.ERCOT_Documents_Info AS d;',
                            N'@d NVARCHAR(30) OUTPUT',
                            @d = @LastDoc OUTPUT;
                    END

                IF (COL_LENGTH(N'vendor.ExcelParser_Info_Log', N'RecordDate') IS NOT NULL)
                    BEGIN
                        EXEC sp_executesql
                            N'SELECT @d = CONVERT(NVARCHAR(30), MAX(g.RecordDate), 120)
                                  FROM vendor.ExcelParser_Info_Log AS g
                                  WHERE g.ExcelParser_Id IN (7, 8, 9, 41, 43);',
                            N'@d NVARCHAR(30) OUTPUT',
                            @d = @LastParse OUTPUT;
                    END

                PRINT CONCAT(N'ERCOT SwitchLegacyOff: newest ERCOT document downloaded ', ISNULL(@LastDoc, N'(unknown)'),
                             N'; newest ExcelParser log row for 7/8/9/41/43 ', ISNULL(@LastParse, N'(unknown)'), N' (server time).');

                IF (@Pending = 0)
                    BEGIN
                        SET @Ready = 1;
                    END
                ELSE
                    BEGIN
                        SET @Waiting = CONCAT(N'stage 3 waits: ', @Pending, N' vendor.ExcelParser_Info_Log row(s) of the parsers still active are parsed but not processed ',
                                              N'(IsComplete = 1, IsProcessed = 0). Re-run later, after ExcelParser''s next pass.');
                    END
            END
    END

IF (@Stage = 1)
    BEGIN
        SET @Ready = CASE WHEN @Problems = N'' THEN 1 ELSE 0 END;
    END

-- -------------------------------------------------------------------------------------
-- The stage: ONE transaction, only when every guard passed and its condition holds.
-- -------------------------------------------------------------------------------------
IF (@Problems <> N'')
    BEGIN
        SET @Refused = 1;

        RAISERROR(N'ERCOT SwitchLegacyOff refused, nothing changed:%s', 16, 1, @Problems);
    END
ELSE IF (@Stage = 0)
    BEGIN
        PRINT N'ERCOT SwitchLegacyOff: all seventeen legacy rows are already inactive; nothing to change.';
    END
ELSE IF (@Ready = 0)
    BEGIN
        PRINT CONCAT(N'ERCOT SwitchLegacyOff: nothing changed - ', @Waiting);
    END
ELSE
    BEGIN
        SELECT @Expected = COUNT(*)
            FROM #ErcotLegacy AS l
            WHERE l.Stage = @Stage
              AND l.WasActive = 1;

        BEGIN TRY
            BEGIN TRANSACTION;

            IF (@Stage = 1)
                BEGIN
                    UPDATE a
                        SET a.IsActive = 0
                        FROM vendor.API_Info AS a
                            JOIN #ErcotLegacy AS l
                                ON  l.Kind = 'API'
                                AND l.Id = a.Id
                                AND l.Name = CONVERT(NVARCHAR(200), a.Name) COLLATE DATABASE_DEFAULT
                        WHERE a.IsActive = 1;

                    SET @Changed = @@ROWCOUNT;
                    SET @Done = N'stage 1 done: no new MIS document enters vendor.ERCOT_Documents_Info. Left: stage 2 (FileDownloader source 1) - re-run this script after the next :47 FileDownloader pass; then stage 3.';
                END
            ELSE IF (@Stage = 2)
                BEGIN
                    UPDATE f
                        SET f.IsActive = 0
                        FROM download.FileDownloader_Info AS f
                            JOIN #ErcotLegacy AS l
                                ON  l.Kind = 'FD'
                                AND l.Id = f.Id
                                AND l.NameOk = 1
                        WHERE f.IsActive = 1;

                    SET @Changed = @@ROWCOUNT;
                    SET @Done = N'stage 2 done: FileDownloader source 1 is off for good (docs/runbooks/filedownloader.md). Left: stage 3 (ExcelParser 7, 8, 9, 41, 43) - re-run this script after ExcelParser''s next pass.';
                END
            ELSE
                BEGIN
                    EXEC sp_executesql
                        N'UPDATE e
                              SET e.IsActive = 0
                              FROM vendor.ExcelParser_Info AS e
                                  JOIN #ErcotLegacy AS l
                                      ON  l.Kind = ''EP''
                                      AND l.Id = e.Id
                                      AND l.Name = CONVERT(NVARCHAR(200), e.Name) COLLATE DATABASE_DEFAULT
                              WHERE e.IsActive = 1;

                          SET @n = @@ROWCOUNT;',
                        N'@n INT OUTPUT',
                        @n = @Changed OUTPUT;

                    SET @Done = N'stage 3 done: the legacy relay is off. Next (§10 step 8.4-8.6): the final EH3a pass, the final EH5a pass (@TailReportIds = 0, @Recheck = 1), EH3b, EH5b, EH6 (sql/ERCOT/005, 006, 007), EH7, then 2026-12-18_MakoErcotSwitchDlpOn.sql.';
                END

            IF (@Changed <> @Expected)
                BEGIN
                    SET @Msg = CONCAT(N'stage ', @Stage, N' switched off ', @Changed, N' row(s) where ', @Expected, N' were expected; rolling back.');
                    THROW 51790, @Msg, 1;
                END

            COMMIT TRANSACTION;

            PRINT CONCAT(N'ERCOT SwitchLegacyOff: ', @Changed, N' row(s) switched off; ', @Done);
        END TRY
        BEGIN CATCH
            -- Only this script's own transaction can be open here: it refused to start inside one.
            IF (XACT_STATE() <> 0)
                BEGIN
                    ROLLBACK TRANSACTION;
                END

            SET @Refused = 1;
            SET @Msg = CONCAT(N'ERCOT SwitchLegacyOff FAILED in stage ', @Stage, N' (', ERROR_NUMBER(), N'): ', ERROR_MESSAGE(), N' Rolled back; nothing changed.');

            RAISERROR(N'%s', 16, 1, @Msg);
        END CATCH
    END

-- -------------------------------------------------------------------------------------
-- Report: before -> after.
-- -------------------------------------------------------------------------------------
UPDATE l
    SET l.NowActive = ISNULL(a.IsActive, 0)
    FROM #ErcotLegacy AS l
        JOIN vendor.API_Info AS a
            ON a.Id = l.Id
    WHERE l.Kind = 'API';

UPDATE l
    SET l.NowActive = ISNULL(f.IsActive, 0)
    FROM #ErcotLegacy AS l
        JOIN download.FileDownloader_Info AS f
            ON f.Id = l.Id
    WHERE l.Kind = 'FD';

IF (OBJECT_ID(N'vendor.ExcelParser_Info', N'U') IS NOT NULL AND COL_LENGTH(N'vendor.ExcelParser_Info', N'IsActive') IS NOT NULL)
    BEGIN
        EXEC sp_executesql
            N'UPDATE l
                  SET l.NowActive = ISNULL(e.IsActive, 0)
                  FROM #ErcotLegacy AS l
                      JOIN vendor.ExcelParser_Info AS e
                          ON e.Id = l.Id
                  WHERE l.Kind = ''EP'';';
    END

SELECT @Report = STRING_AGG(CAST(CONCAT(N'  stage ', l.Stage, N'  ',
                                        CASE l.Kind WHEN 'API' THEN N'vendor.API_Info ' WHEN 'FD' THEN N'download.FileDownloader_Info ' ELSE N'vendor.ExcelParser_Info ' END,
                                        l.Id, N'  ', ISNULL(l.FoundName, N'(no row)'), N'  IsActive ',
                                        ISNULL(CONVERT(NVARCHAR(1), l.WasActive), N'-'), N' -> ', ISNULL(CONVERT(NVARCHAR(1), l.NowActive), N'-'),
                                        CASE WHEN ISNULL(l.WasActive, 0) <> ISNULL(l.NowActive, 0) THEN N'   (changed)' ELSE N'' END) AS NVARCHAR(MAX)), NCHAR(10))
                    WITHIN GROUP (ORDER BY l.Stage, l.Id)
    FROM #ErcotLegacy AS l;

PRINT CONCAT(N'ERCOT SwitchLegacyOff - before -> after:', NCHAR(10), @Report);

IF (@Refused = 1)
    BEGIN
        SET NOEXEC ON;
    END
GO

SET NOEXEC OFF;
GO

DROP TABLE IF EXISTS #ErcotLegacy;
GO
