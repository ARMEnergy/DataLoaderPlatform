USE [Mako];
GO

/*
    FileDownloader loader - 999 - drop the objects 001-003 create, in dependency order
    (procedures -> type -> table). 🔒 PROD write: owner only.

    🔒 Mako is a shared production database (43 schemas). This script drops EXACTLY these
    five download.-qualified objects and nothing else:

        download.usp_MergeFileDownloaderFile
        download.usp_GetFileDownloaderQueue
        download.usp_StampFileDownloaderRow
        download.FileDownloaderFileTvp
        download.FileDownloader_File        (the manifest - its rows are lost)

    It must NEVER touch the objects the standalone app owns and this loader only reads or
    stamps: download.FileDownloader_Info, the v_*_Not_Downloaded views, the per-source
    document tables, vendor.ERCOT_Documents_Info, vendor.GasQuest_Gulf_South_Document_Info,
    download.usp_Sync_Download_Links. A test enforces the list above.

    Use it to change the TVP's shape (a type cannot be ALTERed while a proc references it):
    999, then 001-003 again.
*/

IF (OBJECT_ID('download.usp_MergeFileDownloaderFile', 'P') IS NOT NULL)
    BEGIN
        DROP PROCEDURE download.usp_MergeFileDownloaderFile;
    END
GO

IF (OBJECT_ID('download.usp_GetFileDownloaderQueue', 'P') IS NOT NULL)
    BEGIN
        DROP PROCEDURE download.usp_GetFileDownloaderQueue;
    END
GO

IF (OBJECT_ID('download.usp_StampFileDownloaderRow', 'P') IS NOT NULL)
    BEGIN
        DROP PROCEDURE download.usp_StampFileDownloaderRow;
    END
GO

IF (TYPE_ID('download.FileDownloaderFileTvp') IS NOT NULL)
    BEGIN
        DROP TYPE download.FileDownloaderFileTvp;
    END
GO

IF (OBJECT_ID('download.FileDownloader_File', 'U') IS NOT NULL)
    BEGIN
        DROP TABLE download.FileDownloader_File;
    END
GO
