# Step plans for Invoke-MakoSwitch.ps1 (dot-sourced). One entry per loader; phases in order.
# The completion markers are the ones each script leaves behind and the switch scripts' GUARDs
# read (extracted 2026-12-21 from the scripts' own headers and bodies). Validate after any change:
#     .\scripts\Invoke-MakoSwitch.ps1 -Loader <L> -Validate
# which checks every file exists, every setting's DECLARE matches exactly once, and every Done
# query runs (read-only) on the server.

# ---- Done-query builders (each returns a T-SQL boolean expression) ----------------------------
function EP([string] $Obj, [string] $Name) { "EXISTS (SELECT 1 FROM sys.extended_properties AS ep WHERE ep.class = 1 AND ep.major_id = OBJECT_ID(N'$Obj') AND ep.minor_id = 0 AND ep.name = N'$Name')" }
function DF([string] $Obj, [string] $Text) { "EXISTS (SELECT 1 FROM sys.sql_modules AS m WHERE m.object_id = OBJECT_ID(N'$Obj') AND m.definition LIKE N'%$Text%')" }
function IXN([string] $Tbl, [string] $Idx) { "EXISTS (SELECT 1 FROM sys.indexes AS i WHERE i.object_id = OBJECT_ID(N'$Tbl') AND i.name = N'$Idx')" }
function UXN([string] $Tbl, [string] $Idx) { "EXISTS (SELECT 1 FROM sys.indexes AS i WHERE i.object_id = OBJECT_ID(N'$Tbl') AND i.name = N'$Idx' AND i.is_unique = 1)" }
function TBL([string] $Tbl) { "OBJECT_ID(N'$Tbl', N'U') IS NOT NULL" }
function NOOBJ([string] $Obj) { "OBJECT_ID(N'$Obj') IS NULL" }
function COL([string] $Tbl, [string] $Col) { "COL_LENGTH(N'$Tbl', N'$Col') IS NOT NULL" }
function OP([string] $Proc) { "EXISTS (SELECT 1 FROM sys.parameters AS p WHERE p.object_id = OBJECT_ID(N'$Proc', N'P') AND p.name = N'@CaughtUp' AND p.is_output = 1)" }
function OFF([string] $Tbl, [int[]] $Ids) { "NOT EXISTS (SELECT 1 FROM $Tbl AS a WHERE a.Id IN ($($Ids -join ', ')) AND ISNULL(a.IsActive, 0) = 1)" }
function ALL([string[]] $Cond) { '(' + ($Cond -join ' AND ') + ')' }
function ANY([string[]] $Cond) { '(' + ($Cond -join ' OR ') + ')' }
function Q([string] $Cond) { "SELECT CASE WHEN $Cond THEN 1 ELSE 0 END;" }
# A setting's DECLARE: the text before the default (leading blanks ignored), the default, the text after.
function Decl([string] $Before, [string] $Default, [string] $After) {
    '(?m)^(?<pre>\s*' + [regex]::Escape($Before) + ')' + [regex]::Escape($Default) + '(?<post>' + [regex]::Escape($After) + ')'
}

$Again = @{
    Budget   = 'stopped at the \d+-minute budget'
    CaughtUp = 'SwitchDlpOn: not caught up yet'
}

# =================================================================================== EUROSTAT
$euTables = 'nrg_cb_gasm', 'nrg_ti_gasm', 'nrg_te_gasm', 'nrg_cb_pem'
$Plans['Eurostat'] = @{ Phases = @(
    @{ Name = 'Prepare'; When = 'After the shadow and your approval of the label list; outside 06:00-07:00 CT (legacy run 06:05). The legacy keeps running.'
       After = 'Next: -Phase Switch, a weekday after the 06:05 legacy run has processed, or an evening.'
       Steps = @(
        @{ Id = 'H1'; File = 'sql\Eurostat\hotfixes\2026-12-16_MakoEurostatTables.sql'; Window = 'Avoid 05:45-07:15'
           Done = Q (ALL (@($euTables | ForEach-Object { UXN "ESTAT.$_" "UX_$($_)_NaturalKey" }) + @($euTables | ForEach-Object { TBL "ESTAT.$($_)_Removed" }) + @($euTables | ForEach-Object { DF "staging.usp_API_Eurostat_$($_)_Process" '(Eurostat H1,' }))) }
        @{ Id = 'H2'; File = 'sql\Eurostat\hotfixes\2026-12-16_MakoEurostatChddRebuild.sql'; Window = 'Avoid 05:45-07:15'
           Done = Q (ALL @((TBL 'ESTAT.nrg_chdd_m_Legacy'), (UXN 'ESTAT.nrg_chdd_m' 'UX_nrg_chdd_m_NaturalKey'), (DF 'staging.usp_API_Eurostat_nrg_chdd_m_Process' '(Eurostat H2,'))) }
        # P6c (2026-12-21): a proc created before the skip-already-merged filter is re-created.
        @{ Id = 'H3-005'; File = 'sql\Eurostat\005_MergeEurostatToMako.sql'; Done = Q (ALL @((OP 'DLP.merge_eurostat'), (DF 'DLP.merge_eurostat' 'P6c: only rows the'))) }
        @{ Id = 'H4'; File = 'sql\Eurostat\hotfixes\2026-12-16_MakoEurostatViews.sql'
           Done = Q (ALL @('v_nrg_cb_gasm', 'v_nrg_ti_gasm', 'v_nrg_te_gasm', 'v_nrg_cb_pem', 'v_nrg_chdd_m' | ForEach-Object { DF "ESTAT.$_" '(Eurostat H4,' })) }
    ) }
    @{ Name = 'Switch'; When = 'A weekday after the 06:05 legacy run has processed, or an evening. Stops the legacy, enables the merge, catches up, sweeps ghosts.'
       After = 'Then the design §10 step 9 checks. DropLegacy (-Phase Later) no sooner than 30 days from now.'
       Steps = @(
        @{ Id = 'LegacyOff'; File = 'sql\Eurostat\hotfixes\2026-12-18_MakoEurostatSwitchLegacyOff.sql'; Window = 'Avoid 05:45-07:15'
           Done = Q (OFF 'vendor.API_Info' @(37, 38, 39, 40, 41)) }
        @{ Id = 'DlpOn'; File = 'sql\Eurostat\hotfixes\2026-12-18_MakoEurostatSwitchDlpOn.sql'; Again = $Again.CaughtUp
           Retry = 'The scheduled merge keeps catching up after each Eurostat run; re-run the phase later to finish and sweep.'
           Settings = @{ MaxTotalSeconds = (Decl 'DECLARE @MaxTotalSeconds INT = ' '7200' ',') } }
        @{ Id = 'H5-Ghosts'; File = 'sql\Eurostat\hotfixes\2026-12-16_MakoEurostatGhostSweep.sql'
           Review = ' SKIPPED: \d+ ghost row'; ReviewText = 'A table was skipped: its ghosts exceed 2% of its rows. Review them, then run the script by hand with a larger @MaxDeleteFraction for that table.' }
    ) }
    @{ Name = 'Later'; When = '30+ days after the switch. DESTRUCTIVE: drops the legacy staging tables and procs (-Set @{ Confirm = ''DROP Eurostat legacy staging and procs'' }).'
       After = 'Eurostat legacy objects dropped.'
       Steps = @(
        @{ Id = 'DropLegacy'; File = 'sql\Eurostat\hotfixes\2026-12-16_MakoEurostatDropLegacy.sql'
           Settings = @{ Confirm = (Decl 'DECLARE @Confirm NVARCHAR(100) = ' "N''" ';'); DropArchives = (Decl 'DECLARE @DropArchives BIT = ' '0' ';') } }
    ) }
) }

# =================================================================================== TCENERGY
$tcH7b = ALL @((DF 'vendor.v_TC_Energy_Gas_Day_Summary' '(TCEnergy H7b,'), (DF 'canada.V_NGTL_GP_MMCF' '(TCEnergy H7b,'))
$Plans['TCEnergy'] = @{ Phases = @(
    @{ Name = 'Prepare'; When = 'After the shadow; 13:00-16:00 CT, away from the legacy ticks. The legacy keeps running.'
       After = 'Next: -Phase Switch on a weekday after 11:30 CT, with -Set @{ IncludeGpMmcf = 1 } only if gate G-T1 passed (else 0).'
       Steps = @(
        @{ Id = 'H1'; File = 'sql\TCEnergy\hotfixes\2026-12-16_MakoTcEnergyGasDaySummary.sql'; Window = 'Only 13:00-16:00'
           Done = Q (ALL @((UXN 'vendor.TC_Energy_Gas_Day_Summary' 'UX_TC_Energy_Gas_Day_Summary_NaturalKey'), (TBL 'vendor.TC_Energy_Gas_Day_Summary_Removed'), (DF 'staging.usp_TC_Energy_Gas_Day_Summary_Process' '(TCEnergy H1,'))) }
        @{ Id = 'H2'; File = 'sql\TCEnergy\hotfixes\2026-12-16_MakoTcEnergyNgtlE6M3.sql'; Window = 'Only 13:00-16:00'
           Done = Q (ALL @((COL 'canada.TC_Energy_NGTL_E6M3' 'PublishedAt'), (DF 'staging.usp_TC_Energy_NGTL_E6M3_Process' '(TCEnergy H2,'))) }
        @{ Id = 'H3'; File = 'sql\TCEnergy\hotfixes\2026-12-16_MakoTcEnergyNgtlOutages.sql'; Window = 'Only 13:00-16:00'
           Done = Q (ALL @((EP 'canada.TC_Energy_NGTL_Outages' 'DLP_L25_1_Corrected'), (DF 'staging.usp_TC_Energy_NGTL_Outages_Process' '(TCEnergy H3,'))) }
        @{ Id = 'H4'; File = 'sql\TCEnergy\hotfixes\2026-12-16_MakoTcEnergyNgtlGpMmcf.sql'; Window = 'Only 13:00-16:00'
           Done = Q (ALL @((TBL 'canada.NGTL_GP_MMCF_Removed'), (COL 'canada.NGTL_GP_MMCF' 'IsLegacySignConvention'), (DF 'staging.usp_NGTL_GP_MMCF_Process' '(TCEnergy H4,'))) }
    ) }
    @{ Name = 'Switch'; When = 'A weekday, 13:00-16:00 CT (H5-H7b), then the stop (after 11:30). Requires -Set @{ IncludeGpMmcf = 0 or 1 } (1 only if gate G-T1 passed).'
       Require = @('IncludeGpMmcf')
       After = 'Then the design §10 step 9 checks. If G-T1 passes later, re-run this phase with -Set @{ IncludeGpMmcf = 1 }.'
       Steps = @(
        # H5-H7b: 13:00-16:00 like H1-H4 (SwitchLegacyOff's ORDER header); the stop itself: a weekday after 11:30.
        @{ Id = 'H5-005'; File = 'sql\TCEnergy\005_MergeTCEnergyToMako.sql'; Window = 'Weekday; Only 13:00-16:00'; Done = Q (OP 'DLP.merge_tcenergy') }
        @{ Id = 'H6-006'; File = 'sql\TCEnergy\006_MergeTCEnergyGpMmcfToMako.sql'; Window = 'Only 13:00-16:00'; Done = Q (OP 'DLP.merge_tcenergy_gpmmcf') }
        # H7 after H7b would undo H7b, so H7 also counts as done once H7b is.
        @{ Id = 'H7'; File = 'sql\TCEnergy\hotfixes\2026-12-16_MakoTcEnergyViews.sql'; Window = 'Only 13:00-16:00'
           Done = Q (ANY @((DF 'canada.V_TC_Energy_NGTL_Transport' '(TCEnergy H7,'), $tcH7b)) }
        @{ Id = 'H7b'; File = 'sql\TCEnergy\hotfixes\2026-12-16_MakoTcEnergySignViews.sql'; Window = 'Only 13:00-16:00'; Done = Q $tcH7b }
        @{ Id = 'LegacyOff'; File = 'sql\TCEnergy\hotfixes\2026-12-18_MakoTcEnergySwitchLegacyOff.sql'; Window = 'Weekday; After 11:30'
           Done = Q (ALL @((OFF 'vendor.API_Info' @(16, 24, 25)), "({{IncludeGpMmcf}} = 0 OR $(OFF 'vendor.API_Info' @(23)))"))
           Settings = @{ IncludeGpMmcf = (Decl 'DECLARE @IncludeGpMmcf BIT = ' '0' ';') } }
        @{ Id = 'DlpOn'; File = 'sql\TCEnergy\hotfixes\2026-12-18_MakoTcEnergySwitchDlpOn.sql'; Again = $Again.CaughtUp
           Retry = 'The scheduled merge keeps catching up after each TCEnergy run; re-run the phase later (same IncludeGpMmcf) to finish.'
           Settings = @{ IncludeGpMmcf = (Decl 'DECLARE @IncludeGpMmcf   BIT = ' '0' ','); MaxTotalSeconds = (Decl '@MaxTotalSeconds INT = ' '1800' ',') } }
    ) }
    @{ Name = 'Later'; When = '30+ days after ALL FOUR feeds switched. DESTRUCTIVE (-Set @{ Confirm = ''DROP TCEnergy legacy staging and procs'' }).'
       After = 'TCEnergy legacy objects dropped.'
       Steps = @(
        @{ Id = 'DropLegacy'; File = 'sql\TCEnergy\hotfixes\2026-12-16_MakoTcEnergyDropLegacy.sql'
           Settings = @{ Confirm = (Decl 'DECLARE @Confirm      NVARCHAR(100) = ' "N''" ';'); DropArchives = (Decl 'DECLARE @DropArchives BIT           = ' '0' ';') } }
    ) }
) }

# ============================================================ SHARED vendor.Operations_Forecast (SoCalGas + PGE)
$sharedSteps = @(
    @{ Id = 'SH1'; File = 'sql\SoCalGas\hotfixes\2026-12-16_MakoOperationsForecastShared1_Schema.sql'; Window = 'Only 00:15-04:15'
       Done = Q (EP 'vendor.Operations_Forecast' 'DLP_OF_SH1') }
    @{ Id = 'SH2'; File = 'sql\SoCalGas\hotfixes\2026-12-16_MakoOperationsForecastShared2_Backfill.sql'; Window = 'Only 00:15-04:15'
       Done = Q (EP 'vendor.Operations_Forecast' 'DLP_OF_SH2'); Again = 'row\(s\) still pending\. Re-run SH2'
       Retry = 'Re-run the phase in the next quiet window (00:15-04:15 CT); the backfill resumes.'
       # The budget is cut to end 45 minutes before 04:15, leaving the offline PK rebuild inside the window.
       FitMinutes = 'MaxMinutes'; ReserveMinutes = 45
       Settings = @{ MaxMinutes = (Decl '@MaxMinutes INT          = ' '200' ',') } }
    @{ Id = 'SH3'; File = 'sql\SoCalGas\hotfixes\2026-12-16_MakoOperationsForecastShared3_IndexesViews.sql'; Window = 'Only 00:15-04:15'
       Done = Q (EP 'vendor.Operations_Forecast' 'DLP_OF_SH3') }
)
$sharedPhase = @{ Name = 'Shared'; When = 'Once for SoCalGas AND PGE, by whichever goes first; 00:15-04:15 CT. SH2 may take several nights.'
                  After = 'Shared vendor.Operations_Forecast changes complete (marker DLP_OF_SH3). Next: -Phase Prepare.'; Steps = $sharedSteps }

# =================================================================================== SOCALGAS
$Plans['SoCalGas'] = @{ Phases = @(
    $sharedPhase
    @{ Name = 'Prepare'; When = 'After the Shared phase; away from the 04:15 CT maintenance run. The legacy keeps running.'
       After = 'Next: -Phase Switch, an evening after 22:40 CT.'
       Steps = @(
        @{ Id = 'SC-H1'; File = 'sql\SoCalGas\hotfixes\2026-12-16_MakoSoCalGasLegacyPatch.sql'; Window = 'Avoid 04:00-04:30'
           Done = Q (DF 'vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_Maintenance_Impact' '(SoCalGas SC-H1,') }
        @{ Id = 'SC-H2-005'; File = 'sql\SoCalGas\005_MergeSoCalGasToMako.sql'; Done = Q (OP 'DLP.merge_socalgas') }
    ) }
    @{ Name = 'Switch'; When = 'An evening after 22:40 CT (the day''s final is in arm, the legacy 22:05 run has processed).'
       After = 'Then the design §10 step 9 checks. DropLegacy (-Phase Later) no sooner than 30 days from now.'
       Steps = @(
        @{ Id = 'LegacyOff'; File = 'sql\SoCalGas\hotfixes\2026-12-18_MakoSoCalGasSwitchLegacyOff.sql'; Window = 'Only 22:40-23:59'
           Done = Q (OFF 'vendor.API_Info' @(3, 6, 7)) }
        @{ Id = 'SC-H3'; File = 'sql\SoCalGas\hotfixes\2026-12-16_MakoSoCalGasArchiveAdopted.sql'; Done = Q (EP 'vendor.Operations_Forecast' 'DLP_OF_SC_H3') }
        @{ Id = 'PGE-sum-before'; Kind = 'ChecksumBefore'; Key = 'PGE-rows'; SourceIds = '2, 3, 6, 7, 8, 9'; Text = 'checksum of the PG&E rows (sources 2, 3, 6-9) before the catch-up' }
        @{ Id = 'DlpOn'; File = 'sql\SoCalGas\hotfixes\2026-12-18_MakoSoCalGasSwitchDlpOn.sql'; Again = $Again.CaughtUp
           Retry = 'The scheduled merge keeps catching up after each SoCalGas run; re-run the phase later to finish.'
           Settings = @{ MaxTotalSeconds = (Decl 'DECLARE @MaxTotalSeconds INT = ' '1800' ',') } }
        @{ Id = 'PGE-sum-after'; Kind = 'ChecksumAfter'; Key = 'PGE-rows'; SourceIds = '2, 3, 6, 7, 8, 9'; Text = 'the PG&E rows must be unchanged by the catch-up' }
    ) }
    @{ Name = 'Later'; When = '30+ days after the switch. Drops the two SoCalGas wrapper procs.'
       After = 'SoCalGas wrappers dropped. The shared drop runs last of all, from PGE -Phase Later2.'
       Steps = @(
        @{ Id = 'DropLegacy'; File = 'sql\SoCalGas\hotfixes\2026-12-16_MakoSoCalGasDropLegacy.sql'
           Done = Q (ALL @((NOOBJ 'vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_Daily_Operations'), (NOOBJ 'vendor.usp_Operations_Forecast_Process_Raw_SoCalGas_Maintenance_Impact'))) }
    ) }
) }

# =================================================================================== PGE
$pgeTempRowsRounded = "NOT EXISTS (SELECT 1 FROM vendor.Operations_Forecast AS t WHERE t.SourceId IN (SELECT s.Id FROM vendor.Operations_Forecast_Source AS s WHERE s.Name IN (N'PG&E Supply & Demand', N'PG&E Supply & Demand Forecast', N'PG&E Supply & Demand Actual')) AND t.OperationId = (SELECT o.Id FROM vendor.Operations_Forecast_Operation AS o WHERE o.Name = N'COMPOSITE TEMPERATURE') AND ISNULL(t.IsDLP, 0) = 0 AND t.OperationValue <> ROUND(t.OperationValue, 1))"
$Plans['PGE'] = @{ Phases = @(
    $sharedPhase
    @{ Name = 'Prepare'; When = 'After the Shared phase; away from the 10:05 CT legacy PG&E run. The legacy keeps running.'
       After = 'Next: -Phase Switch, a weekday after 16:00 CT.'
       Steps = @(
        @{ Id = 'PG-H1'; File = 'sql\PGE\hotfixes\2026-12-16_MakoPgeLegacyCorrections.sql'; Window = 'Avoid 09:45-10:30'
           Done = Q (EP 'vendor.Operations_Forecast' 'DLP_OF_PG_H1') }
        @{ Id = 'PG-H2-005'; File = 'sql\PGE\005_MergePGEToMako.sql'; Done = Q (OP 'DLP.merge_pge') }
    ) }
    @{ Name = 'Switch'; When = 'A weekday after 16:00 CT (after the ~13:00 PT plan).'
       After = 'Then the design §10 step 9 checks. DropLegacy (-Phase Later) no sooner than 30 days from now.'
       Steps = @(
        @{ Id = 'LegacyOff'; File = 'sql\PGE\hotfixes\2026-12-18_MakoPgeSwitchLegacyOff.sql'; Window = 'Weekday; After 16:00'
           Done = Q (OFF 'vendor.API_Info' @(8, 9, 10, 11)) }
        @{ Id = 'PG-H3'; File = 'sql\PGE\hotfixes\2026-12-16_MakoPgeArchiveAdopted.sql'; Done = Q (EP 'vendor.Operations_Forecast' 'DLP_OF_PG_H3') }
        @{ Id = 'PG-H1-again'; File = 'sql\PGE\hotfixes\2026-12-16_MakoPgeLegacyCorrections.sql'; Done = Q $pgeTempRowsRounded }
        @{ Id = 'SoCal-sum-before'; Kind = 'ChecksumBefore'; Key = 'SoCalGas-rows'; SourceIds = '1, 4, 5'; Text = 'checksum of the SoCalGas rows (sources 1, 4, 5) before the catch-up' }
        @{ Id = 'DlpOn'; File = 'sql\PGE\hotfixes\2026-12-18_MakoPgeSwitchDlpOn.sql'; Again = $Again.CaughtUp
           Retry = 'The scheduled merge keeps catching up after each PGE run; re-run the phase later to finish.'
           Settings = @{ MaxTotalSeconds = (Decl 'DECLARE @MaxTotalSeconds INT = ' '1800' ',') } }
        @{ Id = 'SoCal-sum-after'; Kind = 'ChecksumAfter'; Key = 'SoCalGas-rows'; SourceIds = '1, 4, 5'; Text = 'the SoCalGas rows must be unchanged by the catch-up' }
    ) }
    @{ Name = 'Later'; When = '30+ days after the switch. Drops the six PG&E wrapper procs.'
       After = 'PG&E wrappers dropped. When BOTH modules are switched and both DropLegacy scripts ran, 30 quiet days later: -Phase Later2.'
       Steps = @(
        @{ Id = 'DropLegacy'; File = 'sql\PGE\hotfixes\2026-12-16_MakoPgeDropLegacy.sql'
           Done = Q (ALL @('Storage_Activity_Actual', 'Storage_Activity_Forecast', 'Supply_Demand_Actual', 'Supply_Demand_Forecast', 'Storage_Activity', 'Supply_Demand' | ForEach-Object { NOOBJ "vendor.usp_Operations_Forecast_Process_Raw_PGE_$_" })) }
    ) }
    @{ Name = 'Later2'; When = 'LAST OF ALL: both module switches, both DropLegacy scripts, and 30 quiet days. Drops the shared legacy raw proc and table.'
       After = 'The shared legacy objects are dropped.'
       Steps = @(
        @{ Id = 'DropShared'; File = 'sql\PGE\hotfixes\2026-12-16_MakoOperationsForecastDropLegacyShared.sql'
           Done = Q (ALL @((NOOBJ 'vendor.usp_Operations_Forecast_Process_Raw'), (NOOBJ 'vendor.Operations_Forecast_Raw'))) }
    ) }
) }

# =================================================================================== GASLYTICS
$gaEvent = { param($n) "EXISTS (SELECT 1 FROM vendor.Gaslytics_Pipeline_Flows_BuildEvent AS e WHERE e.EventName = '$n')" }
$Plans['Gaslytics'] = @{ Phases = @(
    @{ Name = 'Prepare'; When = 'Between two legacy runs (every 10 min). The legacy keeps running.'
       After = 'Next: -Phase Switch, an evening after the 20:31 CT posting.'
       Steps = @(
        @{ Id = 'H1'; File = 'sql\Gaslytics\hotfixes\2026-12-16_MakoGaslyticsSmallTables.sql'
           Done = Q (ALL @((IXN 'vendor.Gaslytics_14_Day_Ahead' 'IX_Gaslytics_14_Day_Ahead_dlp_last_update'), (IXN 'vendor.Gaslytics_Market_Balances' 'IX_Gaslytics_Market_Balances_dlp_last_update'), (COL 'vendor.Gaslytics_14_Day_Ahead' 'ReportDate'), (DF 'staging.usp_API_Gaslytics_14_Day_Ahead_Process' '(Gaslytics H1,'), (DF 'staging.usp_API_Gaslytics_Market_Balances_Process' '(Gaslytics H1,'))) }
        @{ Id = 'H4a'; File = 'sql\Gaslytics\hotfixes\2026-12-16_MakoGaslyticsViewsSmall.sql'
           Done = Q (ALL @((DF 'vendor.v_Gaslytics_14_Day_Ahead' '(Gaslytics H4a)'), (DF 'vendor.v_Gaslytics_Market_Balances' '(Gaslytics H4a)'))) }
    ) }
    @{ Name = 'Switch'; When = 'An evening after the 20:31 CT posting. H2a is long (hours); the catch-up runs overnight and may need a second night.'
       After = 'Then the design §9 step 9 checks, and the step 10 config release: Loaders:Gaslytics DailyRequestBudget 18000, BackfillStopAtRequests 15000. DropLegacy / DropOldTables (-Phase Later) no sooner than 30 days from the swap.'
       Steps = @(
        @{ Id = 'LegacyOff'; File = 'sql\Gaslytics\hotfixes\2026-12-18_MakoGaslyticsSwitchLegacyOff.sql'; Window = 'After 20:31'
           Done = Q (OFF 'vendor.API_Info' @(63, 64, 65)) }
        @{ Id = 'H2a-Build'; File = 'sql\Gaslytics\hotfixes\2026-12-16_MakoGaslyticsPipelineFlowsBuild.sql'
           Done = Q (ANY @((ALL @((& $gaEvent 'V1_PART_COMPLETE'), (& $gaEvent 'V2_PART_COMPLETE'))), (& $gaEvent 'SWAP')))
           Again = "$($Again.Budget)|SKIPPED - V2 was written|SKIPPED - vendor\.API_Info Id 65"
           Retry = 'Re-run the phase to resume (finished months are skipped); after a "V2 was written" skip, wait 30 minutes.'
           Settings = @{ V1MaxMinutes = (Decl '@MaxMinutes        INT          = ' 'NULL' ','); V2MaxMinutes = (Decl '@MaxMinutes INT = ' 'NULL' ';') } }
        @{ Id = 'H2b-Swap'; File = 'sql\Gaslytics\hotfixes\2026-12-16_MakoGaslyticsPipelineFlowsSwap.sql'
           Done = Q (ALL @((TBL 'vendor.Gaslytics_Pipeline_Flows_Old'), (NOOBJ 'vendor.Gaslytics_Pipeline_Flows_New'), (COL 'vendor.Gaslytics_Pipeline_Flows' 'IsDLP'), (DF 'staging.usp_API_Gaslytics_Pipeline_Flows_Process_V2' '(Gaslytics H2b'))) }
        # The P6d marker (2026-12-22, seek plans), so a proc from before it is re-created.
        @{ Id = 'H3-005'; File = 'sql\Gaslytics\005_MergeGaslyticsToMako.sql'; Done = Q (ALL @((OP 'DLP.merge_gaslytics'), (DF 'DLP.merge_gaslytics' 'P6d: look each row up'))) }
        @{ Id = 'H4b'; File = 'sql\Gaslytics\hotfixes\2026-12-16_MakoGaslyticsViewsPipelineFlows.sql'
           Done = Q (ALL @((DF 'vendor.v_Gaslytics_Pipeline_Flows' '(Gaslytics H4b)'), (DF 'vendor.v_Gaslytics_Pipeline_Flows_V2' '(Gaslytics H4b)'))) }
        @{ Id = 'DlpOn'; File = 'sql\Gaslytics\hotfixes\2026-12-18_MakoGaslyticsSwitchDlpOn.sql'; Again = $Again.CaughtUp
           Retry = 'The scheduled merge keeps going (900 s per run); re-run the phase the next night to finish and sweep.'
           Settings = @{ MaxTotalSeconds = (Decl 'DECLARE @MaxTotalSeconds INT = ' '28800' ',') } }
        @{ Id = 'H5-Ghosts'; File = 'sql\Gaslytics\hotfixes\2026-12-16_MakoGaslyticsGhostSweep.sql'; Done = Q (& $gaEvent 'GHOST_SWEEP')
           Again = $Again.Budget; Retry = 'Re-run the phase to resume the sweep (swept months find nothing).'
           Review = '; [1-9]\d* scope\(s\) skipped'; ReviewText = 'The sweep completed but skipped scopes whose ghosts exceed 2% (listed above). Review them; re-run the script by hand with a larger @MaxDeleteFraction if they are real deletions.'
           Settings = @{ MaxMinutes = (Decl '@MaxMinutes        INT          = ' 'NULL' ';') } }
    ) }
    @{ Name = 'Later'; When = '30+ days after the swap. DESTRUCTIVE: -Set @{ Confirm = ''DROP Gaslytics legacy staging and procs'' } then, separately, the old tables (~182 GB).'
       After = 'Gaslytics legacy objects dropped.'
       Steps = @(
        @{ Id = 'DropLegacy'; File = 'sql\Gaslytics\hotfixes\2026-12-16_MakoGaslyticsDropLegacy.sql'
           Settings = @{ Confirm = (Decl 'DECLARE @Confirm NVARCHAR(100) = ' "N''" ';') } }
    ) }
    @{ Name = 'Later2'; When = '30+ days after the swap. DESTRUCTIVE: -Set @{ Confirm = ''DROP Gaslytics_Pipeline_Flows_Old and _V2'' } drops ~182 GB.'
       After = 'The old pipeline-flows tables are dropped.'
       Steps = @(
        @{ Id = 'DropOldTables'; File = 'sql\Gaslytics\hotfixes\2026-12-16_MakoGaslyticsDropOldTables.sql'
           Done = Q (ALL @((NOOBJ 'vendor.Gaslytics_Pipeline_Flows_Old'), (NOOBJ 'vendor.Gaslytics_Pipeline_Flows_V2')))
           Settings = @{ Confirm = (Decl 'DECLARE @Confirm NVARCHAR(100) = ' "N''" ';') } }
    ) }
) }

# =================================================================================== ERCOT
$erFc = 'LF_By_Model_Study_Area', 'LF_By_Model_Weather_Zone', 'WPP_Hourly_Actual_Forecast_Geo', 'SPP_Hourly_Actual_Forecast_Geo'
$erEH1 = 'ercot.Actual_System_Load_by_Forecast_Zone', 'ercot.Fuel_Mix', 'vendor.ERCOT_DAM_Load_Zone_Hub_Prices', 'vendor.ERCOT_RTM_Load_Zone_Hub_Prices', 'vendor.ERCOT_Price_Corrections', 'vendor.ERCOT_SCED_Price_Corrections'
$erViews = 'ercot.V_Actual_System_Load_by_Forecast_Zone', 'ercot.V_LF_By_Model_Study_Area', 'ercot.V_LF_By_Model_Weather_Zone', 'ercot.V_WPP_Hourly_Actual_Forecast_Geo', 'ercot.V_SPP_Hourly_Actual_Forecast_Geo', 'ercot.V_Fuel_Mix', 'vendor.v_ERCOT_DAM_Settlement_Point_Prices', 'vendor.v_ERCOT_DAM_Load_Zone_Hub_Prices', 'vendor.v_ERCOT_RTM_Load_Zone_Hub_Prices', 'vendor.v_ERCOT_DAM_Hourly_LMPs', 'vendor.v_ERCOT_LMPSROSNODENP', 'vendor.v_ERCOT_Price_Corrections', 'vendor.v_ERCOT_SCED_Price_Corrections'
$erSwappedFc = ALL @($erFc | ForEach-Object { EP "ercot.$_" 'DLP_ERCOT_EH3b' })
# Each forecast table reconciled once by EH3a (its _New marker) or already swapped: SwitchLegacyOff stage 1's test.
$erForecastReady = ALL @($erFc | ForEach-Object { ANY @((EP "ercot.$($_)_New" 'DLP_ERCOT_EH3a'), (EP "ercot.$_" 'DLP_ERCOT_EH3b')) })
$erLegacyOff = ALL @((OFF 'vendor.API_Info' @(12, 13, 14, 22, 27, 28, 29, 30, 32, 42, 44)), (OFF 'download.FileDownloader_Info' @(1)), (OFF 'vendor.ExcelParser_Info' @(7, 8, 9, 41, 43)))
# EH5a's catch-up level, as SwitchLegacyOff stage 1 judges it (the _Build log may not exist yet: IF keeps the
# statement that names it from being compiled).
$erScedBuiltEnough = @"
IF ($(EP 'vendor.ERCOT_LMPSROSNODENP' 'DLP_ERCOT_EH5b'))
    SELECT 1;
ELSE IF (OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_Build', N'U') IS NULL OR OBJECT_ID(N'vendor.ERCOT_LMPSROSNODENP_New', N'U') IS NULL)
    SELECT 0;
ELSE IF (NOT EXISTS (SELECT 1 FROM vendor.ERCOT_LMPSROSNODENP_Build))
    SELECT 0;
ELSE
    SELECT CASE WHEN (SELECT COUNT_BIG(*) FROM vendor.ERCOT_LMPSROSNODENP AS l WHERE l.ReportId > (SELECT MAX(b.ReportIdTo) FROM vendor.ERCOT_LMPSROSNODENP_Build AS b)) <= 3000000 THEN 1 ELSE 0 END;
"@
$Plans['ERCOT'] = @{ Phases = @(
    @{ Name = 'Prepare'; When = 'After the >= 14-day shadow (two Sundays); each in the quiet window 00:15-04:15 CT. EH4''s census reads ~250M rows (-Set @{ CensusFrom = ''yyyy-MM-dd'' } resumes it). The legacy keeps running.'
       After = 'Next: -Phase Build, off-hours, repeated until the switch.'
       Steps = @(
        @{ Id = 'EH1'; File = 'sql\ERCOT\hotfixes\2026-12-17_MakoErcotSmallTables.sql'; Window = 'Only 00:15-04:15'
           Done = Q (ALL @($erEH1 | ForEach-Object { EP $_ 'DLP_ERCOT_EH1' })) }
        @{ Id = 'EH2'; File = 'sql\ERCOT\hotfixes\2026-12-17_MakoErcotDamSpp.sql'; Window = 'Only 00:15-04:15'
           Done = Q (ALL @((EP 'vendor.ERCOT_DAM_Settlement_Point_Prices' 'DLP_ERCOT_EH2'), (UXN 'vendor.ERCOT_DAM_Settlement_Point_Prices' 'UX_ERCOT_DAM_Settlement_Point_Prices_Natural'))) }
        @{ Id = 'EH4'; File = 'sql\ERCOT\hotfixes\2026-12-17_MakoErcotDamLmp.sql'; Window = 'Only 00:15-04:15'
           Done = Q (EP 'vendor.ERCOT_DAM_Hourly_LMPs' 'DLP_ERCOT_EH4')
           Settings = @{ CensusFrom = (Decl 'DECLARE @CensusFrom DATE = ' 'NULL' ';') } }
    ) }
    @{ Name = 'Build'; When = 'Off-hours, every night or so until the switch (the script expects re-runs to keep up with the legacy). Each step''s @MaxMinutes is cut to end 30 minutes before 07:00 unless given with -Set (per step).'
       After = 'Builds are current. Next: -Phase Switch on an evening after 18:07 CT (after the open items are settled); keep running -Phase Build nightly until then.'
       Steps = @(
        # EH5a first (2026-12-22). EH3a has no "built" skip, so with EH3a first the phase stopped
        # after it every night (its Done is the swap) and never reached EH5a. EH5a is skipped once
        # built enough. EH3a's PostDone is SwitchLegacyOff stage 1's own test, so the phase completes
        # only when both builds are ready for the switch.
        @{ Id = 'EH5a'; File = 'sql\ERCOT\hotfixes\2026-12-17_MakoErcotScedBuild.sql'; Window = 'Avoid 07:00-18:00'
           Done = $erScedBuiltEnough; Again = $Again.Budget; Retry = 'Re-run the phase the next night to resume.'
           FitMinutes = 'MaxMinutes'; ReserveMinutes = 30
           Settings = @{ MaxMinutes = (Decl '@MaxMinutes     INT = ' 'NULL' ';') } }
        # No "built" skip: a reconciled table still needs the nightly re-sync (the header: re-run up to the switch).
        @{ Id = 'EH3a'; File = 'sql\ERCOT\hotfixes\2026-12-17_MakoErcotForecastBuild.sql'; Window = 'Avoid 07:00-18:00'
           Done = Q $erSwappedFc; PostDone = Q $erForecastReady
           Again = $Again.Budget; Retry = 'Re-run the phase the next night to resume (until every table prints "every posted month reconciles").'
           FitMinutes = 'MaxMinutes'; ReserveMinutes = 30
           Settings = @{ MaxMinutes = (Decl 'DECLARE @MaxMinutes INT = ' 'NULL' ',') } }
    ) }
    @{ Name = 'Switch'; When = 'One evening after 18:07 CT. SwitchLegacyOff needs three runs: the phase stops after stage 1 and 2 - re-run it after the next :47 FileDownloader pass, then after ExcelParser''s next pass. The catch-up can take ~17 h.'
       After = 'Then the design §10 step 9 checks. DropLegacy (-Phase Later) no sooner than 30 days from now.'
       Steps = @(
        @{ Id = 'LegacyOff'; File = 'sql\ERCOT\hotfixes\2026-12-18_MakoErcotSwitchLegacyOff.sql'; Window = 'Avoid 07:00-18:07'
           Done = Q $erLegacyOff
           Retry = 'One stage per run: re-run the phase after the next :47 FileDownloader pass (stage 2), then after ExcelParser''s next pass (stage 3).' }
        # Skipped once swapped (EH3b's marker); finished when THIS run reports all four tables reconciled
        # (the _New markers already exist from the Build phase, so they alone prove nothing).
        @{ Id = 'EH3a-final'; File = 'sql\ERCOT\hotfixes\2026-12-17_MakoErcotForecastBuild.sql'; Done = Q $erSwappedFc
           PostDone = Q (ALL @($erFc | ForEach-Object { EP "ercot.$($_)_New" 'DLP_ERCOT_EH3a' }))
           MustSay = @{ Pattern = 'every posted month reconciles'; Count = 4 }
           Again = $Again.Budget; Retry = 'Re-run the phase to resume the final forecast pass.' }
        @{ Id = 'EH5a-final'; File = 'sql\ERCOT\hotfixes\2026-12-17_MakoErcotScedBuild.sql'
           Done = Q (ANY @((EP 'vendor.ERCOT_LMPSROSNODENP_New' 'DLP_ERCOT_EH5a'), (EP 'vendor.ERCOT_LMPSROSNODENP' 'DLP_ERCOT_EH5b')))
           Again = $Again.Budget; Retry = 'Re-run the phase to resume the final SCED pass.'
           Settings = @{ TailReportIds = (Decl '@TailReportIds  INT = ' '600' ','); Recheck = (Decl '@Recheck        BIT = ' '0' ',') }
           Fixed = @{ TailReportIds = 0; Recheck = 1 } }
        @{ Id = 'EH3b'; File = 'sql\ERCOT\hotfixes\2026-12-17_MakoErcotForecastSwap.sql'; Done = Q $erSwappedFc }
        @{ Id = 'EH5b'; File = 'sql\ERCOT\hotfixes\2026-12-17_MakoErcotScedSwap.sql'; Done = Q (EP 'vendor.ERCOT_LMPSROSNODENP' 'DLP_ERCOT_EH5b') }
        @{ Id = 'EH6-005'; File = 'sql\ERCOT\005_MergeERCOTToMako.sql'; Done = Q (ALL @((EP 'DLP.MergeCursor' 'DLP_ERCOT_EH6'), (EP 'DLP.merge_ercot' 'DLP_ERCOT_EH6'), (OP 'DLP.merge_ercot'))) }
        @{ Id = 'EH6-006'; File = 'sql\ERCOT\006_MergeERCOTScedToMako.sql'; Done = Q (ALL @((EP 'DLP.merge_ercot_sced' 'DLP_ERCOT_EH6'), (OP 'DLP.merge_ercot_sced'))) }
        @{ Id = 'EH6-007'; File = 'sql\ERCOT\007_MergeERCOTDamLmpToMako.sql'; Done = Q (ALL @((EP 'DLP.merge_ercot_dam_lmp' 'DLP_ERCOT_EH6'), (OP 'DLP.merge_ercot_dam_lmp'))) }
        @{ Id = 'EH7'; File = 'sql\ERCOT\hotfixes\2026-12-17_MakoErcotViews.sql'; Done = Q (ALL @($erViews | ForEach-Object { EP $_ 'DLP_ERCOT_EH7' })) }
        @{ Id = 'DlpOn'; File = 'sql\ERCOT\hotfixes\2026-12-18_MakoErcotSwitchDlpOn.sql'; Again = $Again.CaughtUp
           Retry = 'The scheduled merges keep catching up after each ERCOT run; re-run the phase another night to finish.' }
    ) }
    @{ Name = 'Later'; When = '30+ days after all three merge steps are on. DESTRUCTIVE: -Set @{ Confirm = ''DROP ERCOT legacy relay'' } (DropDocumentRelay = 1 only once FileDownloader source 1 is retired for good).'
       After = 'ERCOT legacy objects dropped.'
       Steps = @(
        @{ Id = 'DropLegacy'; File = 'sql\ERCOT\hotfixes\2026-12-17_MakoErcotDropLegacy.sql'
           Settings = @{ Confirm = (Decl 'DECLARE @Confirm           NVARCHAR(100) = ' "N''" ';'); DropDocumentRelay = (Decl 'DECLARE @DropDocumentRelay BIT           = ' '0' ';') } }
    ) }
) }
