USE [Mako];
GO

-- =====================================================================================
-- Gaslytics H1 REVERT - restores staging.usp_API_Gaslytics_14_Day_Ahead_Process and
-- staging.usp_API_Gaslytics_Market_Balances_Process to their production definitions as
-- captured read-only on 2026-12-16 (scratchpad\gaslytics-baseline\*.sql, sys.sql_modules).
--
-- WHERE IT RUNS    ARMH-OPSDB01 / Mako. 🔒 PROD write: owner only.
-- WHAT IT CHANGES  CREATE OR ALTER of the two procs (permissions are kept). Bodies are
--                  verbatim from the capture, original layout, including the commented
--                  CREATE TABLE notes; only "CREATE" became "CREATE OR ALTER".
-- WHAT IT DOES NOT CHANGE
--                  H1's schema changes (new columns, natural-key PKs, nullable API_Log_Id)
--                  and the O6 delete stay: the design never reverts schema (P8, §8.7).
--                  ⚠ With the natural-key PKs in place, these append-only procs FAIL on a
--                  key that already exists - e.g. the 14-day proc re-storing a late-published
--                  previous vintage (D3), or any key the merge already wrote. Revert them only
--                  together with a manual PK revert (see H1's header), which is itself
--                  possible only while no merge-written row (API_Log_Id NULL) exists.
-- RE-RUNNABLE      Yes.
-- GUARD            The first batch refuses unless BOTH tables still have their legacy
--                  (API_Log_Id, Id) primary key. It raises an error and sets NOEXEC ON,
--                  so the CREATE OR ALTER batches below compile but do not run. The last
--                  batch sets NOEXEC OFF again.
-- =====================================================================================

IF (NOT EXISTS (
            SELECT 1
                FROM sys.indexes AS i
                    JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 1
                    JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE i.object_id = OBJECT_ID(N'vendor.Gaslytics_14_Day_Ahead')
                  AND i.is_primary_key = 1
                  AND c.name = N'API_Log_Id'
        )
    OR NOT EXISTS (
            SELECT 1
                FROM sys.indexes AS i
                    JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 1
                    JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE i.object_id = OBJECT_ID(N'vendor.Gaslytics_Market_Balances')
                  AND i.is_primary_key = 1
                  AND c.name = N'API_Log_Id'
        ))
    BEGIN
        RAISERROR(N'H1 revert refused: the natural-key primary keys from H1 are still in place, and the restored append-only procs would fail on them. Revert the PKs first (see H1''s header). Nothing changed.', 16, 1);
        SET NOEXEC ON;
    END
GO

CREATE OR ALTER PROCEDURE staging.usp_API_Gaslytics_14_Day_Ahead_Process
AS
BEGIN

	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 63

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC


			INSERT INTO vendor.Gaslytics_14_Day_Ahead
			(
			    RecordDate,
			    API_Log_Id,
			    flowDate,
			    lastModifiedDate,
			    forecastDate,
			    dateFrequency,
			    dateFrequencyDesc,
			    modelId,
			    modelType,
			    modelTypeId,
			    marketType,
			    marketTypeId,
			    functionType,
			    functionTypeId,
			    pointOfView,
			    domain,
			    domainId,
			    region,
			    regionId,
			    subregion,
			    subregionId,
			    uom,
			    volume
			)

			SELECT	RecordDate,
					API_Log_Id,
					flowDate,
					lastModifiedDate,
					forecastDate,
					dateFrequency,
					dateFrequencyDesc,
					modelId,
					modelType,
					modelTypeId,
					marketType,
					marketTypeId,
					functionType,
					functionTypeId,
					pointOfView,
					domain,
					domainId,
					region,
					regionId,
					subregion,
					subregionId,
					uom,
					volume
				FROM staging.API_Gaslytics_14_Day_Ahead
				WHERE	API_Log_Id = @API_Log_Id


			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.API_Gaslytics_14_Day_Ahead R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())

END



--CREATE TABLE vendor.Gaslytics_14_Day_Ahead
--(
--Id int NOT NULL IDENTITY(1, 1),
--RecordDate datetime NOT NULL ,
--API_Log_Id int NOT NULL,
--flowDate DATETIME ,
--lastModifiedDate DATETIME ,
--forecastDate DATE ,
--dateFrequency nvarchar (150) ,
--dateFrequencyDesc nvarchar (150) ,
--modelId nvarchar (150) ,
--modelType nvarchar (150) ,
--modelTypeId INT,
--marketType nvarchar (150) ,
--marketTypeId INT ,
--functionType nvarchar (150) ,
--functionTypeId INT ,
--pointOfView nvarchar (150) ,
--domain nvarchar (150) ,
--domainId INT ,
--region nvarchar (150) ,
--regionId INT ,
--subregion nvarchar (150) ,
--subregionId INT ,
--uom nvarchar (150) ,
--volume FLOAT
--) ON [PRIMARY]
--GO
--ALTER TABLE vendor.Gaslytics_14_Day_Ahead ADD CONSTRAINT PK_Gaslytics_14_Day_Ahead PRIMARY KEY CLUSTERED (API_Log_Id, Id) ON [PRIMARY]
--GO
GO

CREATE OR ALTER PROCEDURE staging.usp_API_Gaslytics_Market_Balances_Process
AS
BEGIN

	--RETURN;

	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @API_Log_Id INT = 0,
			@API_Id INT = 64

	WHILE EXISTS (SELECT TOP (1) 1 FROM vendor.API_Info_Log WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id)
		BEGIN
			SELECT TOP (1) @API_Log_Id = Id
				FROM vendor.API_Info_Log
				WHERE API_Id = @API_Id AND IsComplete = 1 AND IsProcessed = 0 AND Id > @API_Log_Id
				ORDER BY Id ASC


			INSERT INTO vendor.Gaslytics_Market_Balances
			(
			    RecordDate,
			    API_Log_Id,
			    flowDate,
			    lastModifiedDate,
			    dateFrequency,
			    dateFrequencyDesc,
			    domain,
			    domainId,
			    region,
			    regionId,
			    subregion,
			    subregionId,
			    geographyType,
			    geographyPov,
			    geographyPovId,
			    modelId,
			    concept,
			    category,
			    rowOrderRanking,
			    uom,
			    value
			)


			SELECT	RecordDate,
					API_Log_Id,
					flowDate,
					lastModifiedDate,
					dateFrequency,
					dateFrequencyDesc,
					domain,
					domainId,
					region,
					regionId,
					subregion,
					subregionId,
					geographyType,
					geographyPov,
					geographyPovId,
					modelId,
					concept,
					category,
					rowOrderRanking,
					uom,
					value
				FROM staging.API_Gaslytics_Market_Balances
				WHERE	API_Log_Id = @API_Log_Id


			UPDATE vendor.API_Info_Log
				SET IsProcessed = 1
				WHERE Id = @API_Log_Id

		END

	-- Clean up. Delete "Raw" data that iss over a month old
	DELETE R
		FROM staging.API_Gaslytics_Market_Balances R
				JOIN vendor.API_Info_Log A ON R.API_Log_Id = A.Id
		WHERE (A.IsProcessed = 1 AND R.RecordDate < DATEADD(WEEK, -1, GETDATE())) OR R.RecordDate < DATEADD(MONTH, -1, GETDATE())

END



--CREATE TABLE vendor.Gaslytics_Market_Balances
--(
--Id int NOT NULL IDENTITY(1, 1),
--RecordDate datetime NOT NULL ,
--API_Log_Id int NOT NULL,
--flowDate DATE ,
--lastModifiedDate DATETIME,
--dateFrequency nvarchar (150) ,
--dateFrequencyDesc nvarchar (150) ,
--domain nvarchar (150) ,
--domainId INT,
--region nvarchar (150) ,
--regionId INT ,
--subregion nvarchar (150) ,
--subregionId INT ,
--geographyType nvarchar (150) ,
--geographyPov nvarchar (150) ,
--geographyPovId INT ,
--modelId INT ,
--concept nvarchar (150) ,
--category nvarchar (150) ,
--rowOrderRanking INT ,
--uom nvarchar (150) ,
--value FLOAT
--) ON [PRIMARY]
--GO
--ALTER TABLE vendor.Gaslytics_Market_Balances ADD CONSTRAINT PK_Gaslytics_Market_Balances PRIMARY KEY CLUSTERED (API_Log_Id, Id) ON [PRIMARY]
--GO
GO

-- End of the guarded section: always switch execution back on.
SET NOEXEC OFF;
GO
