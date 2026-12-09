-- =====================================================================================
-- StormVista hotfix 2026-12-09 - seed the six ISO regions StormVista added on 2026-12-04
--
-- WHY
--   Every StormVista run since 2026-12-05 has failed a growing set of Regional units
--   (120, 250, 382, 516, 644 on 12-05..12-09), all with the same error:
--       Regional ... pw_cdd regiso: unknown region column(s) [caisonorthwest, canada,
--       frcc, northwest, southeast, sppwest] not in the seeded set for regiso
--       - reseed dbo.Region.
--
--   Starting with the 2026-12-04 init date, StormVista's regiso files carry six new
--   columns. The loader rejects an unknown region column by design (it cannot map it to
--   a RegionId), so the whole file fails. Most models switched at once: 132 of 160
--   regiso units per init date fail from 12-05 on, and init dates up to 12-03 are
--   unaffected. Older files are fine after this change too, because a seeded region
--   that is MISSING from a file is tolerated.
--
-- WHAT THIS DOES
--   Adds the six regions to RegionSetCode 'iso' as Ordinals 22-27, in the order the
--   loader's error listed them (which is their order in the file). The ISO set goes
--   from 21 to 27 regions. Ordinal only decides whether the loader logs a "columns
--   reordered" warning, so if the vendor's real order differs nothing fails.
--   Inserts only: no existing row is updated or deleted. Re-running is a no-op.
--
-- AFTER RUNNING
--   No release is needed: the loader reads dbo.Region at the start of each run. Failed
--   units are re-attempted on the next run, so the backlog since 2026-12-04 loads then.
--
-- Target: ARMH-OPSDB01 / StormVista
-- =====================================================================================
USE StormVista;
GO

MERGE dbo.Region AS tgt
USING (VALUES
    ('iso', 'caisonorthwest',  22),
    ('iso', 'canada',          23),
    ('iso', 'frcc',            24),
    ('iso', 'northwest',       25),
    ('iso', 'southeast',       26),
    ('iso', 'sppwest',         27)
) AS src (RegionSetCode, RegionName, Ordinal)
   ON tgt.RegionSetCode = src.RegionSetCode AND tgt.RegionName = src.RegionName
WHEN NOT MATCHED BY TARGET THEN
    INSERT (RegionSetCode, RegionName, Ordinal)
    VALUES (src.RegionSetCode, src.RegionName, src.Ordinal);
GO

-- Verify: expect 27 rows for 'iso', Ordinals 1..27 with no gaps or duplicates.
SELECT RegionSetCode, COUNT(*) AS Regions, MIN(Ordinal) AS MinOrdinal, MAX(Ordinal) AS MaxOrdinal,
        COUNT(DISTINCT Ordinal) AS DistinctOrdinals
    FROM dbo.Region
    WHERE RegionSetCode = 'iso'
    GROUP BY RegionSetCode;
GO
