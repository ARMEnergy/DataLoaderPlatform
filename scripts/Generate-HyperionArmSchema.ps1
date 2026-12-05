<#
.SYNOPSIS
    Generates the Hyperion arm schema, its TVPs and merge procs, the loader's column registry,
    and the cutover scripts - from the LIVE dbo catalog plus the per-table spec below.

.DESCRIPTION
    Inputs:
      * the live catalog of ARMH-OPSDB01/Hyperion (SELECT only, ApplicationIntent=ReadOnly):
        dbo column NAMES, ORDER and TYPES, the dbo view definitions and their OUTPUT columns
        (cutover 02/99), and dims.*.Name's width;
      * $Spec below: for each table, which vendor JSON field feeds each dbo column, which
        dims table a dbo *Id column resolved through, and the key. The vendor field lists were
        read from live responses on 2026-12-02 (docs\apis\Hyperion.md).

    Owner decisions (2026-12-02, docs\design\Hyperion.md):
      * arm is DENORMALISED: where dbo stores a surrogate id into dims.* (CountyId), arm
        stores the NAME, in a column named as the dbo view exposes it (County). Every other
        column keeps dbo's name, order and type. arm never reads or writes dims;
      * the views keep their exact column lists and become a plain SELECT from arm;
      * no row is dropped for a NULL dimension: every non-key column is nullable;
      * tracking is core.LoadLog work units; nothing here touches dbo.API_* or raw.*.

    Writes (all GENERATED - never hand-edit; re-run this script):
      sql\Hyperion\001_CreateHyperionArmTables.sql
      sql\Hyperion\002_CreateHyperionTvpTypes.sql
      sql\Hyperion\003_CreateHyperionProcedures.sql
      sql\Hyperion\999_DropHyperionObjects.sql
      sql\Hyperion\cutover\01_CopyDboHistoryToArm.sql
      sql\Hyperion\cutover\02_RepointDboViewsToArm.sql
      sql\Hyperion\cutover\99_RevertDboViewsToDbo.sql
      src\DataLoader.Hyperion\HyperionColumns.Generated.cs

    Nothing here writes to the server.
#>
[CmdletBinding()]
param(
    [string] $Server = 'ARMH-OPSDB01',
    [string] $Database = 'Hyperion',
    [string] $RepoRoot = (Split-Path -Parent $PSScriptRoot)
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# ---------------------------------------------------------------------------------------
# The spec. Map: dbo column -> vendor field (string) or @(vendor field, dims table).
# Every dbo column except Id/RecordDate must be mapped, and every vendor field used once.
# Key: dbo column names in arm PRIMARY KEY order (= the dbo merge key, enforced today by a
# unique index with zero duplicates); an *Id key column becomes its name column in arm.
# NullAs: vendor fields whose NULL the legacy proc mapped to a dims member (DucsByOperator
# operator_name -> 'N/A', dims.Operator Id 0) - needed because the field is in the key.
# BatchColumn: the NOT NULL date column cutover\01 copies in monthly batches.
# Compress: PAGE compression (repetitive name columns on the big tables).
# TypeOverride: dbo column -> arm type, where the vendor's values no longer fit dbo's type.
# WIDENING ONLY (integer -> FLOAT, integer -> VARCHAR(n) wide enough for any integer);
# cutover\01 CASTs the dbo value. Each one is a live-verified vendor change (2026-12-03):
#   * rigs.wellpad_id is a string, and since at least 2026-10 ~23% are 'C'-prefixed
#     ('C14924') - CAST(... AS INT) is why dbo.Rigs stopped at 2026-11-14. FracCrews/Wells
#     already store it as VARCHAR(50); Completions follows (also a JSON string today).
#   * productionbywell.*_daily is monthly / days in month (oil_daily 6.966666666666667);
#     dbo stored integers when the vendor sent integers, and CAST(... AS INT) on the
#     fraction is why dbo.ProductionByWell has nothing after 2025-11.
# ---------------------------------------------------------------------------------------
$Spec = [ordered]@{
    Completions = @{
        Endpoint = 'completions'; WindowField = 'start_date'; BatchColumn = 'start_date'
        Key = @('api')
        Map = [ordered]@{
            api = 'api'; ClassId = @('completion_class', 'Class'); CountyId = @('county', 'County')
            OperatorId = @('operator_name', 'Operator'); RegionId = @('region', 'Region')
            start_date = 'start_date'; end_date = 'end_date'; StateId = @('state_ab', 'State')
            SubRegionId = @('sub_region', 'Sub_Region'); Wellpad_Id = 'wellpad_id'
        }
        TypeOverride = @{ Wellpad_Id = 'varchar(50)' }
    }
    DailyFrackedFeet = @{
        Endpoint = 'dailyfrackedfeet'; WindowField = 'date'; BatchColumn = 'date'
        Key = @('date', 'RegionId', 'SubRegionId')
        Map = [ordered]@{
            date = 'date'; Fracked_Feet = 'fracked_feet'; RegionId = @('region', 'Region')
            SubRegionId = @('sub_region', 'Sub_Region')
        }
    }
    DailyProduction = @{
        Endpoint = 'dailyproduction'; WindowField = 'date'; BatchColumn = 'date'
        Key = @('date', 'RegionId', 'SubRegionId')
        Map = [ordered]@{
            date = 'date'; Dry_Gas = 'dry_gas'; RegionId = @('region', 'Region')
            SubRegionId = @('sub_region', 'Sub_Region')
        }
    }
    DucsByOperator = @{
        Endpoint = 'ducsbyoperator'; WindowField = 'date'; BatchColumn = 'date'; Compress = $true
        Key = @('date', 'CountyId', 'OperatorId', 'RegionId', 'StateId', 'SubRegionId')
        NullAs = @{ operator_name = 'N/A' }
        Map = [ordered]@{
            Count = 'count'; CountyId = @('county', 'County'); date = 'date'
            OperatorId = @('operator_name', 'Operator'); RegionId = @('region', 'Region')
            StateId = @('state_ab', 'State'); SubRegionId = @('sub_region', 'Sub_Region')
        }
    }
    FracCrews = @{
        Endpoint = 'fraccrews'; WindowField = 'date'; BatchColumn = 'date'
        Key = @('date', 'Wellpad_Id')
        Map = [ordered]@{
            CountyId = @('county', 'County'); date = 'date'; ClassId = @('frac_class', 'Class')
            Lat = 'lat'; Long = 'long'; OperatorId = @('operator_name', 'Operator')
            RegionId = @('region', 'Region'); ServiceCompanyId = @('service_company', 'Service_Company')
            StateId = @('state_ab', 'State'); SubRegionId = @('sub_region', 'Sub_Region'); Wellpad_Id = 'wellpad_id'
        }
    }
    LongTermForecast = @{
        Endpoint = 'longtermforecast'; WindowField = $null; BatchColumn = 'date'
        Key = @('date', 'RegionId', 'SubRegionId')
        Map = [ordered]@{
            date = 'date'; Gas_Daily = 'gas_daily'; Oil_Daily = 'oil_daily'
            RegionId = @('region', 'Region'); SubRegionId = @('sub_region', 'Sub_Region')
        }
    }
    ProductionByWell = @{
        Endpoint = 'productionbywell'; WindowField = 'date'; BatchColumn = 'date'; Compress = $true
        Key = @('date', 'api')
        Map = [ordered]@{
            api = 'api'; CountyId = @('county', 'County'); date = 'date'; FieldId = @('field_name', 'Field')
            FormationId = @('formation', 'Formation'); Gas_Daily = 'gas_daily'; Gas_Monthly = 'gas_monthly'
            Oil_Daily = 'oil_daily'; Oil_Monthly = 'oil_monthly'; OperatorId = @('operator_name', 'Operator')
            Production_Month = 'production_month'; RangeId = @('range', 'Range'); RegionId = @('region', 'Region')
            Section = 'section'; StateId = @('state_ab', 'State'); SubRegionId = @('sub_region', 'Sub_Region')
            TownshipId = @('township', 'Township'); Water_Daily = 'water_daily'; Water_Monthly = 'water_monthly'
            Well_Name = 'well_name'; Well_No = 'well_no'
        }
        TypeOverride = @{ Gas_Daily = 'float'; Oil_Daily = 'float'; Water_Daily = 'float' }
    }
    Rigs = @{
        Endpoint = 'rigs'; WindowField = 'date'; BatchColumn = 'date'
        Key = @('date', 'Wellpad_Id')
        Map = [ordered]@{
            CountyId = @('county', 'County'); date = 'date'; Lat = 'lat'; Long = 'long'
            OperatorId = @('operator_name', 'Operator'); RegionId = @('region', 'Region')
            ClassId = @('rig_class', 'Class'); StateId = @('state_ab', 'State')
            SubRegionId = @('sub_region', 'Sub_Region'); Wellpad_Id = 'wellpad_id'
        }
        TypeOverride = @{ Wellpad_Id = 'varchar(50)' }
    }
    ShortTermForecast = @{
        Endpoint = 'shorttermforecast'; WindowField = 'date'; BatchColumn = 'Forecast_Run_Date'; Compress = $true
        # Vintage first: the loader's "is this vintage complete" check is a range seek.
        Key = @('Forecast_Run_Date', 'date', 'api')
        Map = [ordered]@{
            api = 'api'; CountyId = @('county_name', 'County'); date = 'date'
            Forecast_Run_Date = 'forecast_run_date'; Gas_Daily = 'gas_daily'; Gas_Monthly = 'gas_monthly'
            Oil_Daily = 'oil_daily'; Oil_Monthly = 'oil_monthly'; OperatorId = @('operator_name', 'Operator')
            RegionId = @('region', 'Region'); StateId = @('state_ab', 'State'); SubRegionId = @('sub_region', 'Sub_Region')
        }
    }
    Wells = @{
        Endpoint = 'wells'; WindowField = 'spud_date'; BatchColumn = 'Spud_Date'
        Key = @('api', 'Spud_Date')
        Map = [ordered]@{
            api = 'api'; Completion_Date = 'completion_date'; CountyId = @('county', 'County')
            Horizontal_Length = 'horizontal_length'; Lat = 'lat'; Lat_Bottomhole = 'lat_bottomhole'
            Lon_Bottomhole = 'lon_bottomhole'; Long = 'long'; Measured_Depth = 'measured_depth'
            OperatorId = @('operator_name', 'Operator'); Permit_Date = 'permit_date'
            Production_First_Date = 'production_first_date'; RegionId = @('region', 'Region')
            Spud_Date = 'spud_date'; StateId = @('state_ab', 'State'); SubRegionId = @('sub_region', 'Sub_Region')
            Total_Vertical_Depth = 'total_vertical_depth'; WellboreTypeId = @('wellbore_type', 'Wellbore_Type')
            Wellpad_Id = 'wellpad_id'
        }
    }
}

# The NAME column arm stores in place of a dbo *Id: exactly the alias every dbo view gives
# that dimension today, so a re-pointed view is a plain column list. Verified against the
# live views below.
$DimColumnName = @{
    Class = 'Class'; County = 'County'; Operator = 'Operator'; Region = 'Region'; State = 'State'
    Sub_Region = 'SubRegion'; Service_Company = 'ServiceCompany'; Field = 'Field'; Formation = 'Formation'
    Range = 'Range'; Township = 'Township'; Wellbore_Type = 'WellboreType'
}

# Every field each endpoint returned on 2026-12-02 (docs\apis\Hyperion.md). The generator
# fails if the Map does not use exactly these, so a field cannot be silently left unloaded.
$VendorFields = @{
    completions       = 'api,completion_class,county,end_date,operator_name,region,start_date,state_ab,sub_region,wellpad_id'
    dailyfrackedfeet  = 'date,fracked_feet,region,sub_region'
    dailyproduction   = 'date,dry_gas,region,sub_region'
    ducsbyoperator    = 'count,county,date,operator_name,region,state_ab,sub_region'
    fraccrews         = 'county,date,frac_class,lat,long,operator_name,region,service_company,state_ab,sub_region,wellpad_id'
    longtermforecast  = 'date,gas_daily,oil_daily,region,sub_region'
    productionbywell  = 'api,county,date,field_name,formation,gas_daily,gas_monthly,oil_daily,oil_monthly,operator_name,production_month,range,region,section,state_ab,sub_region,township,water_daily,water_monthly,well_name,well_no'
    rigs              = 'county,date,lat,long,operator_name,region,rig_class,state_ab,sub_region,wellpad_id'
    shorttermforecast = 'api,county_name,date,forecast_run_date,gas_daily,gas_monthly,oil_daily,oil_monthly,operator_name,region,state_ab,sub_region'
    wells             = 'api,completion_date,county,horizontal_length,lat,lat_bottomhole,long,lon_bottomhole,measured_depth,operator_name,permit_date,production_first_date,region,spud_date,state_ab,sub_region,total_vertical_depth,wellbore_type,wellpad_id'
}

$DimNameLength = 150   # dims.*.Name is VARCHAR(150) on every dims table (verified below)

function Invoke-ReadOnlyQuery([string] $Sql) {
    $cn = New-Object System.Data.SqlClient.SqlConnection (
        "Server=$Server;Database=$Database;Integrated Security=SSPI;ApplicationIntent=ReadOnly;TrustServerCertificate=True")
    try {
        $cn.Open()
        $cmd = $cn.CreateCommand(); $cmd.CommandText = $Sql; $cmd.CommandTimeout = 120
        $t = New-Object System.Data.DataTable
        [void](New-Object System.Data.SqlClient.SqlDataAdapter $cmd).Fill($t)
        return , $t
    } finally { $cn.Dispose() }
}

function Q([string] $name) { '[' + $name.Replace(']', ']]') + ']' }

function Format-SqlType([string] $type, [int] $length) {
    switch ($type) {
        'varchar'  { if ($length -le 0) { throw "VARCHAR(MAX) is not supported." }; return "VARCHAR($length)" }
        'bigint'   { return 'BIGINT' }
        'int'      { return 'INT' }
        'smallint' { return 'SMALLINT' }
        'float'    { return 'FLOAT' }
        'date'     { return 'DATE' }
        'datetime' { return 'DATETIME' }
        default    { throw "Unsupported dbo type '$type'." }
    }
}

function Get-Header([string] $What) {
@"
-- =====================================================================================
-- Hyperion $What
--
-- GENERATED by scripts\Generate-HyperionArmSchema.ps1 from the live catalog of
-- $Server/$Database. Do not hand-edit; re-run the generator.
-- Design: docs\design\Hyperion.md.
-- =====================================================================================
"@
}

$utf8NoBom = New-Object System.Text.UTF8Encoding $false
function Write-Out([string] $RelPath, [string] $Text) {
    $p = Join-Path $RepoRoot $RelPath
    New-Item -ItemType Directory -Force (Split-Path -Parent $p) | Out-Null
    [IO.File]::WriteAllText($p, $Text.Replace("`r`n", "`n").Replace("`n", "`r`n"), $utf8NoBom)
}

# ---------------------------------------------------------------------------------------
# 1. Inputs
# ---------------------------------------------------------------------------------------
$dboCols = Invoke-ReadOnlyQuery @"
SELECT t.name tbl, c.column_id, c.name, ty.name type_name, c.max_length, c.is_nullable
FROM sys.tables t
JOIN sys.columns c ON c.object_id = t.object_id
JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE t.schema_id = SCHEMA_ID('dbo')
ORDER BY t.name, c.column_id
"@
$dimCols = Invoke-ReadOnlyQuery @"
SELECT t.name tbl, c.name, ty.name type_name, c.max_length
FROM sys.tables t
JOIN sys.columns c ON c.object_id = t.object_id
JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE t.schema_id = SCHEMA_ID('dims')
"@
$views = Invoke-ReadOnlyQuery @"
SELECT v.name, m.definition
FROM sys.views v JOIN sys.sql_modules m ON m.object_id = v.object_id
WHERE v.schema_id = SCHEMA_ID('dbo') ORDER BY v.name
"@
$viewCols = Invoke-ReadOnlyQuery @"
SELECT v.name vn, c.column_id, c.name
FROM sys.views v JOIN sys.columns c ON c.object_id = v.object_id
WHERE v.schema_id = SCHEMA_ID('dbo')
ORDER BY v.name, c.column_id
"@
$uniqueIdx = Invoke-ReadOnlyQuery @"
SELECT t.name tbl, i.name idx, STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal) cols
FROM sys.indexes i
JOIN sys.tables t ON t.object_id = i.object_id
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE t.schema_id = SCHEMA_ID('dbo') AND i.is_unique = 1 AND i.is_primary_key = 0
GROUP BY t.name, i.name
"@

# ---------------------------------------------------------------------------------------
# 2. Model
#    Arm   : the arm columns between Id and RecordDate/ModifiedAtUtc, in dbo order. A dbo *Id
#            becomes its name column. Each carries the vendor Field that feeds it and, for a
#            former *Id, the dbo column and dims table cutover\01 translates through.
#    The TVP is exactly Arm (same names, order, types): the loader sends the arm row.
# ---------------------------------------------------------------------------------------
$tables = [System.Collections.Generic.List[object]]::new()
foreach ($name in $Spec.Keys) {
    $s = $Spec[$name]
    $dc = @($dboCols.Rows | Where-Object { $_.tbl -eq $name })
    if ($dc.Count -eq 0) { throw "dbo.$name does not exist." }

    # The arm key must be exactly a unique index dbo already enforces (same set of columns).
    $keySet = ($s.Key | Sort-Object) -join ','
    $proof = @($uniqueIdx.Rows | Where-Object { $_.tbl -eq $name -and ((($_.cols -split ',') | Sort-Object) -join ',') -eq $keySet })
    if ($proof.Count -eq 0) { throw "dbo.$name has no unique index on ($keySet); the arm key would be unverified." }

    $bcRow = @($dc | Where-Object { $_.name -eq $s.BatchColumn })
    if ($bcRow.Count -ne 1) { throw "$name batch column $($s.BatchColumn) is not a dbo column." }
    if ([bool]$bcRow[0].is_nullable) {
        throw "dbo.$name.$($s.BatchColumn) is nullable: cutover\01 would skip rows whose batch column is NULL."
    }

    $nullAs = if ($s.ContainsKey('NullAs')) { $s.NullAs } else { @{} }
    $arm = [System.Collections.Generic.List[object]]::new()
    $usedFields = @{}
    foreach ($row in $dc) {
        $col = [string]$row.name
        if ($col -in 'Id', 'RecordDate') { continue }
        if (-not $s.Map.Contains($col)) { throw "dbo.$name.$col is not mapped in the spec." }
        $m = $s.Map[$col]
        $isKey = $s.Key -contains $col

        if ($m -is [array]) {
            $field = $m[0]; $dim = $m[1]
            $dimName = @($dimCols.Rows | Where-Object { $_.tbl -eq $dim -and $_.name -eq 'Name' })
            if ($dimName.Count -ne 1 -or $dimName[0].type_name -ne 'varchar' -or [int]$dimName[0].max_length -ne $DimNameLength) {
                throw "dims.$dim.Name is not VARCHAR($DimNameLength)."
            }
            if (-not $DimColumnName.ContainsKey($dim)) { throw "No arm column name for dims.$dim." }
            $arm.Add([pscustomobject]@{
                Name = $DimColumnName[$dim]; SqlType = "VARCHAR($DimNameLength)"; Cs = 'Varchar'; Length = $DimNameLength
                IsKey = $isKey; Field = $field; NullAs = $nullAs[$field]; DboColumn = $col; Dim = $dim; Cast = $false
            })
        } else {
            $field = [string]$m
            $type = [string]$row.type_name; $len = [int]$row.max_length
            $cast = $false
            if ($s.ContainsKey('TypeOverride') -and $s.TypeOverride.ContainsKey($col)) {
                $o = [string]$s.TypeOverride[$col]
                if ($type -notin 'int', 'smallint', 'bigint') { throw "$name.$col override: only integer dbo columns may be widened (dbo is $type)." }
                if ($o -eq 'float') { $type = 'float'; $len = 0 }
                elseif ($o -match '^varchar\((\d+)\)$' -and [int]$Matches[1] -ge 20) { $type = 'varchar'; $len = [int]$Matches[1] }
                else { throw "$name.$col override '$o' is not a widening (float, or varchar(n) with n >= 20)." }
                $cast = $true
            }
            $cs = switch ($type) { 'varchar' { 'Varchar' } 'bigint' { 'BigInt' } 'int' { 'Int' } 'smallint' { 'SmallInt' } 'float' { 'Float' } 'date' { 'Date' } 'datetime' { 'DateTime' } }
            $arm.Add([pscustomobject]@{
                Name = $col; SqlType = (Format-SqlType $type $len); Cs = $cs; Length = $(if ($type -eq 'varchar') { $len } else { 0 })
                IsKey = $isKey; Field = $field; NullAs = $nullAs[$field]; DboColumn = $col; Dim = $null; Cast = $cast
            })
        }
        if ($usedFields.ContainsKey($field)) { throw "$name maps vendor field '$field' twice." }
        $usedFields[$field] = $true
    }

    foreach ($col in $s.Map.Keys) { if (-not ($dc | Where-Object { $_.name -eq $col })) { throw "$name maps $col, which dbo.$name does not have." } }
    $dupNames = @($arm | Group-Object Name | Where-Object { $_.Count -gt 1 })
    if ($dupNames.Count -gt 0) { throw "$name has two arm columns named $($dupNames[0].Name)." }
    $expected = ($VendorFields[$s.Endpoint] -split ',' | Sort-Object) -join ','
    $actual = ($usedFields.Keys | Sort-Object) -join ','
    if ($expected -ne $actual) { throw "$name maps fields [$actual] but the vendor returns [$expected]." }
    if ($s.WindowField -and -not $usedFields.ContainsKey($s.WindowField)) { throw "$name window field $($s.WindowField) is not mapped." }

    $keyArm = foreach ($k in $s.Key) { $arm | Where-Object { $_.DboColumn -eq $k } }
    $hasRecordDate = [bool]($dc | Where-Object { $_.name -eq 'RecordDate' })
    $compress = $s.ContainsKey('Compress') -and $s.Compress

    # The re-pointed view must expose exactly what the live view exposes today.
    $vn = "v_$name"
    $vc = @($viewCols.Rows | Where-Object { $_.vn -eq $vn } | ForEach-Object { [string]$_.name })
    if ($vc.Count -eq 0) { throw "dbo.$vn does not exist." }
    $armNames = @('Id') + @($arm | ForEach-Object { $_.Name }) + $(if ($hasRecordDate) { @('RecordDate') } else { @() })
    foreach ($c in $vc) { if ($armNames -notcontains $c) { throw "dbo.$vn exposes [$c], which arm.$name does not have." } }

    $tables.Add([pscustomobject]@{
        Name = $name; Endpoint = $s.Endpoint; WindowField = $s.WindowField; BatchColumn = $s.BatchColumn
        Arm = $arm; KeyArm = @($keyArm); HasRecordDate = $hasRecordDate; Compress = $compress; ViewColumns = $vc
    })
}

# ---------------------------------------------------------------------------------------
# 3. 001 tables
# ---------------------------------------------------------------------------------------
$sb = [Text.StringBuilder]::new()
[void]$sb.AppendLine((Get-Header '001 - arm target tables'))
[void]$sb.AppendLine(@'
/*
    One arm table per Hyperion endpoint, named exactly as its dbo twin so the dbo views can
    be re-pointed (cutover\02). DENORMALISED (owner decision 2026-12-02): where dbo stores a
    surrogate id into the dims.* lookups (CountyId), arm stores the NAME, in a column named as
    the dbo view already exposes it (County). Every other column keeps dbo's name, order and
    type. arm never reads or writes dims. Also:

      - keys on dbo's merge key     enforced in dbo today by a unique index with zero
                                    duplicates, re-verified within complete vendor pulls
                                    (2026-12-02); an id in it becomes the name. dbo's PK was
                                    Id, which enforced nothing;
      - makes every non-key column  nullable: a vendor NULL must never fail or drop a row
                                    (the legacy procs INNER JOINed dims and silently dropped
                                    every FracCrews row once service_company became NULL);
      - adds ModifiedAtUtc          last time the merge inserted or changed the row;
      - PAGE-compresses             DucsByOperator, ProductionByWell and ShortTermForecast,
                                    whose repetitive name columns compress well.

    Id is kept (every view exposes it) as UNIQUE, not the key. DailyProduction keeps
    RecordDate with its legacy meaning (set on insert and on every change).

    WARNING: dbo in this same database holds ~84M live rows in tables with IDENTICAL names.
    Every statement here is arm-qualified; keep it that way.

    Creation-guarded: re-running does NOT alter an existing table.
*/

USE [Hyperion];
GO

IF SCHEMA_ID(N'arm') IS NULL EXEC (N'CREATE SCHEMA [arm] AUTHORIZATION [dbo];');
GO
'@)
foreach ($t in $tables) {
    $keyText = ($t.KeyArm | ForEach-Object { $_.Name }) -join ', '
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('-- ------------------------------------------------------------------------------------')
    [void]$sb.AppendLine("-- $($t.Name)   endpoint $($t.Endpoint)   key ($keyText)")
    [void]$sb.AppendLine('-- ------------------------------------------------------------------------------------')
    [void]$sb.AppendLine("IF OBJECT_ID(N'[arm].$(Q $t.Name)', N'U') IS NULL")
    [void]$sb.AppendLine('BEGIN')
    [void]$sb.AppendLine("    CREATE TABLE [arm].$(Q $t.Name)")
    [void]$sb.AppendLine('    (')
    [void]$sb.AppendLine('        [Id] INT IDENTITY(1,1) NOT NULL,')
    foreach ($c in $t.Arm) {
        $null_ = if ($c.IsKey) { 'NOT NULL' } else { 'NULL' }
        $note = if ($c.Dim) { "   -- dbo.$($c.DboColumn) via dims.$($c.Dim)" } else { '' }
        [void]$sb.AppendLine("        $(Q $c.Name) $($c.SqlType) $null_,$note")
    }
    if ($t.HasRecordDate) {
        [void]$sb.AppendLine("        [RecordDate] DATETIME NULL CONSTRAINT [DF_arm_$($t.Name)_RecordDate] DEFAULT (GETDATE()),")
    }
    [void]$sb.AppendLine("        [ModifiedAtUtc] DATETIME2(3) NOT NULL CONSTRAINT [DF_arm_$($t.Name)_ModifiedAtUtc] DEFAULT (SYSUTCDATETIME()),")
    $with = if ($t.Compress) { ' WITH (DATA_COMPRESSION = PAGE)' } else { '' }
    [void]$sb.AppendLine("        CONSTRAINT [PK_arm_$($t.Name)] PRIMARY KEY CLUSTERED ($((($t.KeyArm | ForEach-Object { Q $_.Name }) -join ', ')))$with,")
    [void]$sb.AppendLine("        CONSTRAINT [UQ_arm_$($t.Name)_Id] UNIQUE NONCLUSTERED ([Id])$with")
    [void]$sb.AppendLine('    );')
    [void]$sb.AppendLine('END')
    [void]$sb.AppendLine('GO')
}
Write-Out 'sql\Hyperion\001_CreateHyperionArmTables.sql' $sb.ToString()

# ---------------------------------------------------------------------------------------
# 4. 002 TVPs (= the arm row)
# ---------------------------------------------------------------------------------------
$sb = [Text.StringBuilder]::new()
[void]$sb.AppendLine((Get-Header '002 - table-valued parameter types'))
[void]$sb.AppendLine(@'
/*
    arm.<Table>_Type is the arm row the loader sends: every arm column except Id, RecordDate
    and ModifiedAtUtc, with the table's names, order and types. Its PRIMARY KEY is the
    table's key, so a batch can never carry a key twice.

    The loader's registry (src\DataLoader.Hyperion\HyperionColumns.Generated.cs) comes from
    the same model: NAME + ORDER + TYPE match, and HyperionTvpContractTests parses this file
    to prove it. A TVP binds BY POSITION.

    Creation-guarded: a type in use cannot be altered; to change one, drop the proc (003),
    drop the type, re-run 002 then 003.
*/

USE [Hyperion];
GO

IF SCHEMA_ID(N'arm') IS NULL EXEC (N'CREATE SCHEMA [arm] AUTHORIZATION [dbo];');
GO
'@)
foreach ($t in $tables) {
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine("IF TYPE_ID(N'[arm].[$($t.Name)_Type]') IS NULL")
    [void]$sb.AppendLine("    CREATE TYPE [arm].[$($t.Name)_Type] AS TABLE")
    [void]$sb.AppendLine('    (')
    foreach ($c in $t.Arm) {
        $null_ = if ($c.IsKey) { 'NOT NULL' } else { 'NULL' }
        [void]$sb.AppendLine("        $(Q $c.Name) $($c.SqlType) $null_,")
    }
    [void]$sb.AppendLine("        PRIMARY KEY ($((($t.KeyArm | ForEach-Object { Q $_.Name }) -join ', ')))")
    [void]$sb.AppendLine('    );')
    [void]$sb.AppendLine('GO')
}
Write-Out 'sql\Hyperion\002_CreateHyperionTvpTypes.sql' $sb.ToString()

# ---------------------------------------------------------------------------------------
# 5. 003 merge procs
# ---------------------------------------------------------------------------------------
$sb = [Text.StringBuilder]::new()
[void]$sb.AppendLine((Get-Header '003 - merge procedures'))
[void]$sb.AppendLine(@'
/*
    arm.usp_Merge_<Table> @Records: one MERGE on the table's key.

      - NOT MATCHED  -> INSERT;
      - MATCHED and any value genuinely differs (EXCEPT: NULL = NULL; names compare under the
        database's case-insensitive collation, as dims lookups did) -> UPDATE the values and
        ModifiedAtUtc (DailyProduction also RecordDate, as the legacy proc did);
      - nothing is deleted.

    Returns one scalar: rows inserted + rows changed. A no-op re-read returns 0.
*/

USE [Hyperion];
GO
'@)
foreach ($t in $tables) {
    $proc = "[arm].[usp_Merge_$($t.Name)]"
    $valueCols = @($t.Arm | Where-Object { -not $_.IsKey })
    $on = ($t.KeyArm | ForEach-Object { "t.$(Q $_.Name) = s.$(Q $_.Name)" }) -join ' AND '
    $allNames = ($t.Arm | ForEach-Object { Q $_.Name }) -join ', '
    $allValues = ($t.Arm | ForEach-Object { "s.$(Q $_.Name)" }) -join ', '
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine("IF OBJECT_ID(N'$proc', N'P') IS NULL")
    [void]$sb.AppendLine("    EXEC (N'CREATE PROCEDURE $proc AS BEGIN SET NOCOUNT ON; END');")
    [void]$sb.AppendLine('GO')
    [void]$sb.AppendLine("ALTER PROCEDURE $proc")
    [void]$sb.AppendLine("    @Records [arm].[$($t.Name)_Type] READONLY")
    [void]$sb.AppendLine('AS')
    [void]$sb.AppendLine('BEGIN')
    [void]$sb.AppendLine('    SET NOCOUNT ON;')
    [void]$sb.AppendLine('    SET XACT_ABORT ON;')
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine("    MERGE [arm].$(Q $t.Name) WITH (HOLDLOCK) AS t")
    [void]$sb.AppendLine('    USING @Records AS s')
    [void]$sb.AppendLine("       ON $on")
    if ($valueCols.Count -gt 0) {
        $tv = ($valueCols | ForEach-Object { "t.$(Q $_.Name)" }) -join ', '
        $sv = ($valueCols | ForEach-Object { "s.$(Q $_.Name)" }) -join ', '
        [void]$sb.AppendLine("    WHEN MATCHED AND EXISTS (SELECT $sv")
        [void]$sb.AppendLine('                             EXCEPT')
        [void]$sb.AppendLine("                             SELECT $tv)")
        [void]$sb.AppendLine('        THEN UPDATE SET')
        foreach ($c in $valueCols) { [void]$sb.AppendLine("            t.$(Q $c.Name) = s.$(Q $c.Name),") }
        if ($t.HasRecordDate) { [void]$sb.AppendLine('            t.[RecordDate] = GETDATE(),') }
        [void]$sb.AppendLine('            t.[ModifiedAtUtc] = SYSUTCDATETIME()')
    }
    [void]$sb.AppendLine('    WHEN NOT MATCHED BY TARGET THEN')
    [void]$sb.AppendLine("        INSERT ($allNames)")
    [void]$sb.AppendLine("        VALUES ($allValues);")
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('    SELECT @@ROWCOUNT;')
    [void]$sb.AppendLine('END')
    [void]$sb.AppendLine('GO')
}
Write-Out 'sql\Hyperion\003_CreateHyperionProcedures.sql' $sb.ToString()

# ---------------------------------------------------------------------------------------
# 6. 999 drop (arm only)
# ---------------------------------------------------------------------------------------
$sb = [Text.StringBuilder]::new()
[void]$sb.AppendLine((Get-Header '999 - drop every arm object this loader created'))
[void]$sb.AppendLine(@'
/*
    Drops the arm procs, TVP types and tables - in that dependency order - and nothing else.

    DANGER: dbo in this database holds the LIVE incumbent dataset (~84M rows) in tables with
    IDENTICAL names, and dims.* belongs to it. Every statement below is arm-qualified and
    must stay so; this script never touches dbo, dims or raw. HyperionSqlScriptTests asserts it.

    After cutover\02 the dbo views read arm: run cutover\99 BEFORE this script, or every
    dbo.v_* view breaks.
*/

USE [Hyperion];
GO
'@)
[void]$sb.AppendLine('')
foreach ($t in $tables) { [void]$sb.AppendLine("DROP PROCEDURE IF EXISTS [arm].[usp_Merge_$($t.Name)];") }
[void]$sb.AppendLine('GO')
[void]$sb.AppendLine('')
foreach ($t in $tables) { [void]$sb.AppendLine("DROP TYPE IF EXISTS [arm].[$($t.Name)_Type];") }
[void]$sb.AppendLine('GO')
[void]$sb.AppendLine('')
foreach ($t in $tables) { [void]$sb.AppendLine("DROP TABLE IF EXISTS [arm].$(Q $t.Name);") }
[void]$sb.AppendLine('GO')
Write-Out 'sql\Hyperion\999_DropHyperionObjects.sql' $sb.ToString()

# ---------------------------------------------------------------------------------------
# 7. cutover\01 copy dbo history into arm, translating ids to names through dims
# ---------------------------------------------------------------------------------------
$sb = [Text.StringBuilder]::new()
[void]$sb.AppendLine((Get-Header 'cutover\01 - copy dbo history into arm'))
[void]$sb.AppendLine(@'
/*
    Run AFTER 001-003 and BEFORE cutover\02, so the views keep their history. Disable the
    legacy loader's two scheduled tasks first (\ETL Tools\Hyperion_API and
    \ETL Tools\Hyperion_API Hourly): rows it writes to dbo after a month is copied are not
    picked up. Pause the Hyperion DLP loader too (its \DLP schedule): the copy's key check
    takes UPDLOCK, HOLDLOCK so a concurrent merge cannot make it fail, but a month batch of
    ~1.5M rows then blocks the loader's merges for its duration.

    Each dbo *Id is translated to its dims NAME (LEFT JOIN: an id with no dims row becomes
    NULL, exactly as the re-pointed views show it). This is the only place arm touches dims,
    and only to read it.

    RESUMABLE AND IDEMPOTENT: a row is copied only if arm has no row with its key, so
    re-running copies only what is missing, and rows DataLoaderPlatform already wrote always
    win (they are newer). One transaction per calendar month of each table's date column,
    newest month first. Id is NOT copied: arm numbers its own rows.

    dbo's keys are unique by id; they stay unique by name as long as dims names are unique
    (verified 2026-12-02: every dims table has as many distinct names as rows). Should two
    ids ever share a name, the batch keeps one row per name key (the highest dbo Id).

    Not copied: rows whose key would be NULL (a NULL dbo key id, or an id missing from dims) -
    counted and printed.

    VOLUME: ~84M rows (ProductionByWell 50.5M, ShortTermForecast 28.6M). The largest month
    batches are ~1.5M rows; size the log for it.
*/

USE [Hyperion];
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'[arm].[ProductionByWell]', N'U') IS NULL
BEGIN
    RAISERROR(N'arm tables (001) are missing. Nothing was copied.', 16, 1);
    SET NOEXEC ON;
END
GO
'@)
foreach ($t in $tables) {
    $keyText = ($t.KeyArm | ForEach-Object { $_.Name }) -join ', '
    $cols = @($t.Arm | ForEach-Object { Q $_.Name })
    $i = 0
    $sel = [System.Collections.Generic.List[string]]::new()
    $joins = [System.Collections.Generic.List[string]]::new()
    foreach ($c in $t.Arm) {
        if ($c.Dim) {
            $i++; $alias = "n$i"
            $sel.Add("$alias.[Name] AS $(Q $c.Name)")
            $joins.Add("            LEFT JOIN dims.$(Q $c.Dim) $alias ON $alias.[Id] = d.$(Q $c.DboColumn)")
        } elseif ($c.Cast) {
            # A widened column (TypeOverride): #batch must carry arm's type, or the NOT EXISTS
            # key match would convert arm's VARCHAR back to INT and fail on 'C14924'.
            $sel.Add("CAST(d.$(Q $c.Name) AS $($c.SqlType)) AS $(Q $c.Name)")
        } else {
            $sel.Add("d.$(Q $c.Name)")
        }
    }
    if ($t.HasRecordDate) { $cols += '[RecordDate]'; $sel.Add('ISNULL(d.[RecordDate], GETDATE()) AS [RecordDate]') }
    $partition = ($t.KeyArm | ForEach-Object { "x.$(Q $_.Name)" }) -join ', '
    $notNullKey = ($t.KeyArm | ForEach-Object { "x.$(Q $_.Name) IS NOT NULL" }) -join ' AND '
    $match = ($t.KeyArm | ForEach-Object { "a.$(Q $_.Name) = x.$(Q $_.Name)" }) -join ' AND '
    $bc = Q $t.BatchColumn
    $xcols = ($cols | ForEach-Object { "x.$_" }) -join ', '

    [void]$sb.AppendLine('')
    [void]$sb.AppendLine("/* $($t.Name) - key ($keyText), batched by month of $($t.BatchColumn) */")
    [void]$sb.AppendLine('DECLARE @min DATE, @hi DATE, @lo DATE, @n BIGINT = 0, @nullKeys BIGINT = 0;')
    [void]$sb.AppendLine("SELECT @min = MIN($bc), @hi = MAX($bc) FROM dbo.$(Q $t.Name);")
    [void]$sb.AppendLine('SET @hi = DATEADD(MONTH, DATEDIFF(MONTH, 0, @hi) + 1, 0);')
    [void]$sb.AppendLine('WHILE @hi > @min')
    [void]$sb.AppendLine('BEGIN')
    [void]$sb.AppendLine('    SET @lo = DATEADD(MONTH, -1, @hi);')
    [void]$sb.AppendLine('    -- SELECT INTO keeps the source columns'' collations, so the key joins below cannot')
    [void]$sb.AppendLine('    -- hit a tempdb collation conflict.')
    [void]$sb.AppendLine('    DROP TABLE IF EXISTS #batch;')
    [void]$sb.AppendLine('    SELECT x.*, ROW_NUMBER() OVER (PARTITION BY ' + $partition + ' ORDER BY x.[DboId] DESC) AS rn')
    [void]$sb.AppendLine('    INTO #batch')
    [void]$sb.AppendLine('    FROM (')
    [void]$sb.AppendLine("        SELECT d.[Id] AS [DboId], $($sel -join ', ')")
    [void]$sb.AppendLine("        FROM dbo.$(Q $t.Name) d")
    foreach ($j in $joins) { [void]$sb.AppendLine($j) }
    [void]$sb.AppendLine("        WHERE d.$bc >= @lo AND d.$bc < @hi")
    [void]$sb.AppendLine('    ) x;')
    [void]$sb.AppendLine("    SELECT @nullKeys += COUNT_BIG(*) FROM #batch x WHERE NOT ($notNullKey);")
    [void]$sb.AppendLine('    BEGIN TRAN;')
    [void]$sb.AppendLine("        INSERT [arm].$(Q $t.Name) ($($cols -join ', '))")
    [void]$sb.AppendLine("        SELECT $xcols")
    [void]$sb.AppendLine('        FROM #batch x')
    [void]$sb.AppendLine("        WHERE x.rn = 1 AND $notNullKey")
    # UPDLOCK, HOLDLOCK: the loader may merge the same key between the check and the insert.
    [void]$sb.AppendLine("          AND NOT EXISTS (SELECT 1 FROM [arm].$(Q $t.Name) a WITH (UPDLOCK, HOLDLOCK) WHERE $match);")
    [void]$sb.AppendLine('        SET @n += @@ROWCOUNT;')
    [void]$sb.AppendLine('    COMMIT;')
    [void]$sb.AppendLine('    DROP TABLE #batch;')
    [void]$sb.AppendLine('    SET @hi = @lo;')
    [void]$sb.AppendLine('END')
    [void]$sb.AppendLine('-- PRINT accepts only scalar expressions (a subquery inside it is Msg 1046 at COMPILE time),')
    [void]$sb.AppendLine('-- so the totals go through variables.')
    [void]$sb.AppendLine("DECLARE @dboRows BIGINT = (SELECT COUNT_BIG(*) FROM dbo.$(Q $t.Name)),")
    [void]$sb.AppendLine("        @armRows BIGINT = (SELECT COUNT_BIG(*) FROM [arm].$(Q $t.Name));")
    [void]$sb.AppendLine("PRINT CONCAT(N'$($t.Name): copied ', @n, N'; skipped (NULL key after translation) ', @nullKeys,")
    [void]$sb.AppendLine("             N'; dbo ', @dboRows, N', arm ', @armRows, N'.');")
    [void]$sb.AppendLine('GO')
}
Write-Out 'sql\Hyperion\cutover\01_CopyDboHistoryToArm.sql' $sb.ToString()

# ---------------------------------------------------------------------------------------
# 8. cutover\02 (plain SELECT over arm, same columns) and \99 (live definitions, verbatim)
# ---------------------------------------------------------------------------------------
$createRx = [regex]'(?is)^\s*CREATE\s+VIEW\s+'
$sb02 = [Text.StringBuilder]::new()
$sb99 = [Text.StringBuilder]::new()
[void]$sb02.AppendLine((Get-Header 'cutover\02 - re-point the dbo views at arm'))
[void]$sb02.AppendLine(@'
/*
    Every dbo.v_<Table> rebuilt as a plain SELECT from arm.<Table>, exposing EXACTLY the
    columns the live view exposes today - same names, same order (the generator reads them
    from the live catalog and fails if arm lacks one). The dims joins are gone: arm stores the
    names the views used to look up. A row whose dimension is NULL is now shown with NULL
    (the old INNER JOINs hid it) - owner decision 2026-12-02.

    CREATE OR ALTER keeps existing permissions. The arm schema is owned by dbo, so the
    ownership chain holds. Run AFTER cutover\01. Rollback: cutover\99.
*/

USE [Hyperion];
GO
'@)
[void]$sb02.AppendLine('')
$armList = ($tables | ForEach-Object { "(N'[arm].$(Q $_.Name)')" }) -join ', '
[void]$sb02.AppendLine("IF EXISTS (SELECT 1 FROM (VALUES $armList) v(n) WHERE OBJECT_ID(v.n, N'U') IS NULL)")
[void]$sb02.AppendLine('BEGIN')
[void]$sb02.AppendLine("    RAISERROR(N'One or more arm tables are missing - run 001 first. No view was changed.', 16, 1);")
[void]$sb02.AppendLine('    SET NOEXEC ON;')
[void]$sb02.AppendLine('END')
[void]$sb02.AppendLine('GO')

[void]$sb99.AppendLine((Get-Header 'cutover\99 - revert the dbo views to dbo'))
[void]$sb99.AppendLine(@'
/*
    Rollback of cutover\02: every view as it was defined on the live server when this file
    was generated, verbatim except CREATE -> CREATE OR ALTER. Running it points the views back
    at the dbo tables and dims (which stop changing once the legacy tasks are disabled).
*/

USE [Hyperion];
GO
'@)

foreach ($t in $tables) {
    $vn = "v_$($t.Name)"
    $v = @($views.Rows | Where-Object { $_.name -eq $vn })
    if ($v.Count -ne 1) { throw "dbo.$vn does not exist." }
    $def = ([string]$v[0].definition).Trim()
    if (-not $createRx.IsMatch($def)) { throw "dbo.$vn does not start with CREATE VIEW." }

    [void]$sb99.AppendLine('')
    [void]$sb99.AppendLine($createRx.Replace($def, 'CREATE OR ALTER VIEW ', 1))
    [void]$sb99.AppendLine('GO')

    [void]$sb02.AppendLine('')
    [void]$sb02.AppendLine("CREATE OR ALTER VIEW [dbo].$(Q $vn)")
    [void]$sb02.AppendLine('AS')
    [void]$sb02.AppendLine("SELECT $((($t.ViewColumns | ForEach-Object { Q $_ }) -join ', '))")
    [void]$sb02.AppendLine("FROM [arm].$(Q $t.Name);")
    [void]$sb02.AppendLine('GO')
}
Write-Out 'sql\Hyperion\cutover\02_RepointDboViewsToArm.sql' $sb02.ToString()
Write-Out 'sql\Hyperion\cutover\99_RevertDboViewsToDbo.sql' $sb99.ToString()

# ---------------------------------------------------------------------------------------
# 9. C# registry
# ---------------------------------------------------------------------------------------
function CsStr([string] $s) { if ([string]::IsNullOrEmpty($s)) { 'null' } else { '"' + $s.Replace('\', '\\').Replace('"', '\"') + '"' } }

$cs = [Text.StringBuilder]::new()
[void]$cs.AppendLine('// <auto-generated>')
[void]$cs.AppendLine("// GENERATED by scripts\Generate-HyperionArmSchema.ps1 from the live catalog of")
[void]$cs.AppendLine("// $Server/$Database. Do not hand-edit; re-run the generator. The SQL in")
[void]$cs.AppendLine('// sql\Hyperion\001-003 comes from the SAME model, so the columns here match the arm')
[void]$cs.AppendLine('// table and its TVP (sql\Hyperion\002) by NAME + ORDER + TYPE.')
[void]$cs.AppendLine('// </auto-generated>')
[void]$cs.AppendLine('#nullable enable')
[void]$cs.AppendLine('')
[void]$cs.AppendLine('namespace DataLoader.Hyperion;')
[void]$cs.AppendLine('')
[void]$cs.AppendLine('internal static partial class HyperionColumns')
[void]$cs.AppendLine('{')
foreach ($t in $tables) {
    [void]$cs.AppendLine("    public static readonly HyperionTable $($t.Name) = new(")
    [void]$cs.AppendLine("        Table: $(CsStr $t.Name),")
    [void]$cs.AppendLine("        Endpoint: $(CsStr $t.Endpoint),")
    [void]$cs.AppendLine("        WindowField: $(CsStr $t.WindowField),")
    [void]$cs.AppendLine('        Columns: new HyperionColumn[]')
    [void]$cs.AppendLine('        {')
    foreach ($c in $t.Arm) {
        [void]$cs.AppendLine("            new($(CsStr $c.Name), $(CsStr $c.Field), HyperionSqlType.$($c.Cs), $($c.Length), IsKey: $($c.IsKey.ToString().ToLowerInvariant()), NullAs: $(CsStr $c.NullAs)),")
    }
    [void]$cs.AppendLine('        });')
    [void]$cs.AppendLine('')
}
[void]$cs.AppendLine('    /// <summary>Every table, in generator order.</summary>')
[void]$cs.AppendLine('    public static readonly IReadOnlyList<HyperionTable> All = new[]')
[void]$cs.AppendLine('    {')
foreach ($t in $tables) { [void]$cs.AppendLine("        $($t.Name),") }
[void]$cs.AppendLine('    };')
[void]$cs.AppendLine('}')
Write-Out 'src\DataLoader.Hyperion\HyperionColumns.Generated.cs' $cs.ToString()

Write-Host "Generated $($tables.Count) table(s) from $Server/$Database."
