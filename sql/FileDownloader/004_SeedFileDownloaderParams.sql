USE [DataLoaderPlatform];
GO

/*
    FileDownloader loader - 004 - seed core.Param credentials.

    Target database: DataLoaderPlatform (NOT Mako - 001-003 target Mako; core.Param lives
    in the platform database beside core.LoadLog). 🔒 PROD write: owner only.

    ============================================================================
    *** DO NOT COMMIT REAL VALUES INTO THIS FILE. ***
    Fill the placeholders in your SSMS session, run it, then close the window WITHOUT
    saving. The guard refuses to run while a placeholder is unchanged, so a half-filled
    script cannot write '<WELLS_FARGO_SFTP_USERNAME>' into core.Param.
    ============================================================================

    Every loader reads ONLY its own rows (core.usp_GetParam @LoaderName, @ParamName), so
    FileDownloader gets its own copy of each credential (decision 2026-12-11):

      COPIED row-to-row, never displayed - the same vendor accounts the Platts and Argus
      loaders use (verified 2026-11-05 by hash: the standalone app's literals equal them):
        Platts/SftpUsername -> FileDownloader/PlattsSftpUsername
        Platts/SftpPassword -> FileDownloader/PlattsSftpPassword
        Argus/Username      -> FileDownloader/ArgusFtpUsername
        Argus/Password      -> FileDownloader/ArgusFtpPassword
      ⚠ A rotation of either vendor account must now update BOTH loaders' rows. Re-running
        this script after rotating the Platts/Argus rows re-copies them.

      TYPED below (no existing row):
        FileDownloader/WellsFargoSftpUsername
        FileDownloader/WellsFargoSftpPrivateKey   the key TEXT, all lines including
                                                  -----BEGIN/END OPENSSH PRIVATE KEY-----
                                                  (the legacy app read it from
                                                  \\arm.local\data\AssetRisk\Models\Wells Fargo\Key\wf_key_20240808;
                                                  2,622 bytes, fits NVARCHAR(4000)).
        FileDownloader/WellsFargoSftpPrivateKeyPassphrase  only if the key is encrypted;
                                                  leave the placeholder as N'' otherwise
                                                  and the row is not written.

    NOT seeded: SppFtpPassword. The SPP sources ship disabled; when enabling them, add the
    row (anonymous-FTP convention: a contact e-mail address) and set
    Loaders:FileDownloader:SppFtpPassword to SEE_DB in appsettings.json.

    Every row here is required by appsettings.json except the Argus pair, which is copied
    now so enabling Argus later is a config change only.
*/

SET ANSI_NULLS ON;
GO
SET QUOTED_IDENTIFIER ON;
GO
SET XACT_ABORT ON;
GO

DECLARE @WellsFargoSftpUsername   NVARCHAR(4000) = N'<WELLS_FARGO_SFTP_USERNAME>';
DECLARE @WellsFargoSftpPrivateKey NVARCHAR(4000) = N'<WELLS_FARGO_SFTP_PRIVATE_KEY>';
DECLARE @WellsFargoKeyPassphrase  NVARCHAR(4000) = N'';

-- Fail closed: an unfilled placeholder must never reach core.Param.
IF (   @WellsFargoSftpUsername   LIKE N'<%>' COLLATE Latin1_General_BIN2
    OR @WellsFargoSftpPrivateKey LIKE N'<%>' COLLATE Latin1_General_BIN2
    OR @WellsFargoKeyPassphrase  LIKE N'<%>' COLLATE Latin1_General_BIN2)
    BEGIN
        THROW 50010, 'Placeholder value still present - fill every placeholder before running.', 1;
    END

IF (@WellsFargoSftpUsername = N'' OR @WellsFargoSftpPrivateKey = N'')
    BEGIN
        THROW 50011, 'Empty credential - core.Param.Value is NOT NULL and a blank value is never correct.', 1;
    END

IF (@WellsFargoSftpPrivateKey NOT LIKE N'-----BEGIN %PRIVATE KEY-----%')
    BEGIN
        THROW 50012, 'WellsFargoSftpPrivateKey must be the key TEXT starting with -----BEGIN ... PRIVATE KEY-----, not a path.', 1;
    END

-- The four copied rows must exist at the source, or the copy would silently seed nothing.
IF ((
        SELECT COUNT(*)
            FROM core.Param
            WHERE (LoaderName = 'Platts' AND ParamName IN ('SftpUsername', 'SftpPassword'))
               OR (LoaderName = 'Argus'  AND ParamName IN ('Username', 'Password'))
    ) <> 4)
    BEGIN
        THROW 50013, 'Expected Platts/SftpUsername, Platts/SftpPassword, Argus/Username, Argus/Password in core.Param.', 1;
    END

DECLARE @Source TABLE (LoaderName VARCHAR(150) NOT NULL, ParamName VARCHAR(150) NOT NULL, [Value] NVARCHAR(4000) NOT NULL);

INSERT @Source (LoaderName, ParamName, [Value])
    SELECT 'FileDownloader', m.TargetName, p.[Value]
        FROM core.Param AS p
            JOIN (VALUES ('Platts', 'SftpUsername', 'PlattsSftpUsername'),
                         ('Platts', 'SftpPassword', 'PlattsSftpPassword'),
                         ('Argus',  'Username',     'ArgusFtpUsername'),
                         ('Argus',  'Password',     'ArgusFtpPassword'))
                 AS m (FromLoader, FromParam, TargetName)
                ON m.FromLoader = p.LoaderName AND m.FromParam = p.ParamName;

INSERT @Source (LoaderName, ParamName, [Value])
    VALUES ('FileDownloader', 'WellsFargoSftpUsername',   @WellsFargoSftpUsername),
           ('FileDownloader', 'WellsFargoSftpPrivateKey', @WellsFargoSftpPrivateKey);

IF (@WellsFargoKeyPassphrase <> N'')
    BEGIN
        INSERT @Source (LoaderName, ParamName, [Value])
            VALUES ('FileDownloader', 'WellsFargoSftpPrivateKeyPassphrase', @WellsFargoKeyPassphrase);
    END

BEGIN TRANSACTION;

    /*
        MERGE, not INSERT: re-running after a rotation updates in place. UQ_Param_LoaderName_ParamName
        keeps it to one row per (LoaderName, ParamName).
    */
    MERGE core.Param AS target
    USING @Source AS source
        ON  target.LoaderName = source.LoaderName
        AND target.ParamName  = source.ParamName

    -- Binary compare: a rotated secret differing only in letter case must still update.
    WHEN MATCHED AND target.[Value] COLLATE Latin1_General_BIN2 <> source.[Value] COLLATE Latin1_General_BIN2 THEN
        UPDATE SET target.[Value] = source.[Value],
                   target.ModifiedAtUtc = SYSUTCDATETIME()

    WHEN NOT MATCHED BY TARGET THEN
        INSERT (DateCreated, LoaderName, ParamName, [Value], ModifiedAtUtc)
        VALUES (GETDATE(), source.LoaderName, source.ParamName, source.[Value], SYSUTCDATETIME());

COMMIT TRANSACTION;
GO

/*
    Verification. Names and lengths only - never select Value: result grids get saved,
    screenshotted and pasted into tickets. Expect 6 rows (7 with a passphrase).
*/
SELECT LoaderName, ParamName, ValueLength = LEN([Value]), ModifiedAtUtc
    FROM core.Param
    WHERE LoaderName = 'FileDownloader'
    ORDER BY ParamName;
GO
