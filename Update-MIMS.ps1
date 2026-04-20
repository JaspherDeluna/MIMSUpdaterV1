#Requires -Version 5.0
<#
.SYNOPSIS
    MIMS Database Auto-Update & File Distribution Tool

.DESCRIPTION
    1. Reads SQL credentials from MCMIMS.UDL
    2. Backs up all current database user permissions (so they are NOT lost)
    3. Restores MCMIMS database from .bak file (WITH REPLACE)
    4. Re-applies saved permissions and fixes any orphaned users
    5. Distributes MIMS data files to connected terminal servers via UNC

.NOTES
    Location : D:\MIMS Auto\Update-MIMS.ps1
    Run As   : Administrator (required for UNC admin-share access to remote servers)
    No installation required -- uses built-in Windows .NET SqlClient and robocopy
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# =============================================================================
#  CONFIGURATION -- Edit these paths if your environment changes
# =============================================================================

# Path to the MCMIMS backup file (as seen from THIS machine)
$BakFile       = "C:\Users\jasph\Downloads\OneDrive_1_4-1-2026\MCMIMS.bak"

# Path to the UDL file containing SQL credentials
$UdlFile       = "D:\MIMS Auto\MCMIMS.UDL"

# Source folder of MIMS data files to push to remote servers
# Files from here will be copied to D:\MIMS on each server listed in servers.txt
$MimsSourceDir = "D:\MIMS\MIMS"

# On each remote server, files land under this admin-share path
# \\SERVER\D$\MIMS  =>  D:\MIMS on the remote server
$RemoteTargetShare = "D`$\MIMS"

# List of target terminal server hostnames (one per line)
$ServersFile   = "D:\MIMS Auto\servers.txt"

# Where logs are saved
$LogDir        = "D:\MIMS Auto\Logs"

# Temp folder name created on the SQL Server when copying the .bak remotely
# (only used when this script runs on a different machine than the SQL Server)
$SqlServerTempFolder = "MIMS_Restore_Temp"

# =============================================================================
#  INITIALISATION
# =============================================================================
$ScriptStart = Get-Date
if (-not (Test-Path $LogDir)) { New-Item -ItemType Directory -Path $LogDir -Force | Out-Null }
$LogFile = Join-Path $LogDir ("MIMS_Update_{0}.log" -f ($ScriptStart | Get-Date -Format 'yyyyMMdd_HHmmss'))

# =============================================================================
#  HELPER: LOGGING
# =============================================================================
function Write-Log {
    param(
        [string]$Message,
        [ValidateSet('INFO','WARN','ERROR','SUCCESS','STEP')][string]$Level = 'INFO'
    )
    $ts   = Get-Date -Format 'yyyy-MM-dd HH:mm:ss'
    $line = "[$ts][$Level] $Message"
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
    $color = switch ($Level) {
        'ERROR'   { 'Red' }
        'WARN'    { 'Yellow' }
        'SUCCESS' { 'Green' }
        'STEP'    { 'Magenta' }
        default   { 'Cyan' }
    }
    Write-Host $line -ForegroundColor $color
}

# =============================================================================
#  HELPER: CONSOLE BANNER -- shows required file locations with status
# =============================================================================
function Show-Banner {
    Clear-Host
    $w = 72
    Write-Host ('=' * $w) -ForegroundColor DarkCyan
    Write-Host '   MIMS Database Auto-Update Tool' -ForegroundColor White
    Write-Host ("   " + ($ScriptStart | Get-Date -Format 'dddd, dd MMMM yyyy  HH:mm')) -ForegroundColor DarkGray
    Write-Host ('=' * $w) -ForegroundColor DarkCyan
    Write-Host ''
    Write-Host '  REQUIRED FILES' -ForegroundColor Yellow
    Write-Host ('  ' + ('-' * ($w - 2))) -ForegroundColor DarkGray

    function Show-FileRow {
        param([string]$Label, [string]$Path, [string]$MissingNote = '')
        $exists = Test-Path $Path
        $tag    = if ($exists) { ' [FOUND]  ' } else { ' [MISSING]' }
        $tcolor = if ($exists) { 'Green'       } else { 'Red'       }
        Write-Host ("  {0,-14}: " -f $Label) -NoNewline -ForegroundColor Gray
        Write-Host $Path -NoNewline -ForegroundColor White
        Write-Host $tag -ForegroundColor $tcolor
        if (-not $exists -and $MissingNote) {
            Write-Host ("  {0,-14}  NOTE: {1}" -f '', $MissingNote) -ForegroundColor DarkYellow
        }
        return $exists
    }

    $bakOk = Show-FileRow 'Backup (.bak)' $BakFile  'Place MCMIMS.bak at the path shown above.'
    $udlOk = Show-FileRow 'Credentials'  $UdlFile   'Place MCMIMS.UDL in D:\MIMS Auto\'

    # MIMS source (optional -- skip if missing)
    $mimsOk    = Test-Path $MimsSourceDir
    $mimsTag   = if ($mimsOk) { ' [FOUND]  ' } else { ' [OPTIONAL]' }
    $mimsColor = if ($mimsOk) { 'Green'       } else { 'DarkYellow'  }
    Write-Host ("  {0,-14}: " -f 'MIMS Files') -NoNewline -ForegroundColor Gray
    Write-Host $MimsSourceDir -NoNewline -ForegroundColor White
    Write-Host $mimsTag -ForegroundColor $mimsColor
    if (-not $mimsOk) {
        Write-Host ("  {0,-14}  NOTE: File distribution will be skipped." -f '') -ForegroundColor DarkGray
    }

    # Servers list (optional)
    $srvOk = Test-Path $ServersFile
    if ($srvOk) {
        $srvCount = @(Get-Content $ServersFile |
            Where-Object { $_.Trim() -ne '' -and -not $_.TrimStart().StartsWith('#') }).Count
        $srvLabel = " [FOUND - $srvCount server(s)]"
        $srvColor = 'Green'
    } else {
        $srvLabel = " [NOT FOUND]"
        $srvColor = 'DarkYellow'
    }
    Write-Host ("  {0,-14}: " -f 'Servers List') -NoNewline -ForegroundColor Gray
    Write-Host $ServersFile -NoNewline -ForegroundColor White
    Write-Host $srvLabel -ForegroundColor $srvColor
    if (-not $srvOk) {
        Write-Host ("  {0,-14}  NOTE: Create servers.txt to enable file distribution." -f '') -ForegroundColor DarkGray
    }

    Write-Host ''
    Write-Host ('  ' + ('-' * ($w - 2))) -ForegroundColor DarkGray
    return ($bakOk -and $udlOk)
}

# =============================================================================
#  HELPER: PARSE UDL FILE
# =============================================================================
function Parse-UDL {
    param([string]$UdlPath)
    # UDL files are UTF-16LE; try Unicode first, then fall back to default
    try   { $lines = Get-Content $UdlPath -Encoding Unicode }
    catch { $lines = Get-Content $UdlPath }

    # The connection string is the first non-comment, non-header line
    $connStr = $lines | Where-Object {
        $_.Trim() -ne '' -and
        $_ -notmatch '^\[oledb\]' -and
        -not $_.TrimStart().StartsWith(';')
    } | Select-Object -First 1

    if (-not $connStr) { throw "Cannot parse connection string from UDL: $UdlPath" }

    $props = @{}
    foreach ($token in ($connStr -split ';')) {
        if ($token -match '=') {
            $idx = $token.IndexOf('=')
            $key = $token.Substring(0, $idx).Trim()
            $val = $token.Substring($idx + 1).Trim().Trim('"')
            $props[$key] = $val
        }
    }

    $server = $props['Data Source']
    if (-not $server) { throw "UDL is missing 'Data Source'." }

    return @{
        Server   = $server
        Database = $props['Initial Catalog']
        UserId   = $props['User ID']
        Password = $props['Password']
    }
}

# =============================================================================
#  HELPER: SQL CONNECTION (no module install -- uses System.Data.SqlClient)
# =============================================================================
function New-SqlConn {
    param([hashtable]$C, [string]$Db = 'master')
    $cs = "Server=$($C.Server);Database=$Db;User ID=$($C.UserId);Password=$($C.Password);Connection Timeout=30;Encrypt=False;"
    $cn = New-Object System.Data.SqlClient.SqlConnection($cs)
    $cn.Open()
    return $cn
}

function Invoke-SqlQuery {
    param([System.Data.SqlClient.SqlConnection]$Conn, [string]$Sql, [int]$Timeout = 300)
    $cmd = $Conn.CreateCommand()
    $cmd.CommandText    = $Sql
    $cmd.CommandTimeout = $Timeout
    $da  = New-Object System.Data.SqlClient.SqlDataAdapter($cmd)
    $dt  = New-Object System.Data.DataTable
    $da.Fill($dt) | Out-Null
    return $dt
}

function Invoke-SqlNonQuery {
    param([System.Data.SqlClient.SqlConnection]$Conn, [string]$Sql, [int]$Timeout = 3600)
    $cmd = $Conn.CreateCommand()
    $cmd.CommandText    = $Sql
    $cmd.CommandTimeout = $Timeout
    return $cmd.ExecuteNonQuery()
}

# =============================================================================
#  STEP 1: BACKUP CURRENT USER PERMISSIONS
# =============================================================================
function Backup-DbPermissions {
    param([hashtable]$C, [string]$DbName)
    Write-Log "Backing up permissions from [$DbName]..." -Level STEP

    try {
        $conn = New-SqlConn -C $C -Db $DbName

        # Collect CREATE USER, role membership, and GRANT/DENY statements
        $sql = @"
SELECT stmt, sort_order FROM (

    -- 1. User creation (skip SQL built-ins)
    SELECT
        'CREATE USER [' + p.name + '] FOR LOGIN [' +
            ISNULL(sl.name, p.name) + ']' +
        CASE WHEN p.default_schema_name IS NOT NULL
             THEN ' WITH DEFAULT_SCHEMA=[' + p.default_schema_name + ']'
             ELSE '' END AS stmt,
        1 AS sort_order
    FROM sys.database_principals p
    LEFT JOIN sys.server_principals sl ON p.sid = sl.sid
    WHERE p.type IN ('S','U','G')
      AND p.name NOT IN ('dbo','guest','INFORMATION_SCHEMA','sys','public')
      AND p.is_fixed_role = 0
      AND p.principal_id > 4

    UNION ALL

    -- 2. Role memberships
    SELECT
        'EXEC sp_addrolemember N''' + r.name + ''', N''' + u.name + '''',
        2
    FROM sys.database_role_members rm
    JOIN sys.database_principals r ON rm.role_principal_id = r.principal_id
    JOIN sys.database_principals u ON rm.member_principal_id = u.principal_id
    WHERE u.name NOT IN ('dbo','guest','INFORMATION_SCHEMA','sys')
      AND u.principal_id > 4

    UNION ALL

    -- 3. Explicit GRANT / DENY on objects and database
    SELECT
        CASE dp.state
            WHEN 'G' THEN 'GRANT '
            WHEN 'D' THEN 'DENY '
            WHEN 'R' THEN 'REVOKE '
            ELSE ''
        END + dp.permission_name + ' ON ' +
        CASE dp.class
            WHEN 1 THEN QUOTENAME(OBJECT_SCHEMA_NAME(dp.major_id)) +
                        '.' + QUOTENAME(OBJECT_NAME(dp.major_id))
            ELSE 'DATABASE::'
        END + ' TO [' + pr.name + ']' +
        CASE dp.state WHEN 'W' THEN ' WITH GRANT OPTION' ELSE '' END,
        3
    FROM sys.database_permissions dp
    JOIN sys.database_principals pr ON dp.grantee_principal_id = pr.principal_id
    WHERE dp.class IN (0,1)
      AND pr.name NOT IN ('dbo','guest','INFORMATION_SCHEMA','sys','public')
      AND pr.principal_id > 4
      AND dp.permission_name NOT IN ('CONNECT')

) x
ORDER BY sort_order
"@
        $rows = Invoke-SqlQuery -Conn $conn -Sql $sql
        $conn.Close()

        $stmts = @($rows | ForEach-Object { $_.stmt })
        Write-Log "  Saved $($stmts.Count) permission statement(s)." -Level INFO
        return $stmts
    }
    catch {
        Write-Log "  Could not read permissions (DB may not exist yet): $_" -Level WARN
        return @()
    }
}

# =============================================================================
#  STEP 2: RESTORE DATABASE
# =============================================================================
function Restore-MimsDatabase {
    param([hashtable]$C, [string]$DbName, [string]$LocalBakPath)

    Write-Log "Preparing database restore for [$DbName]..." -Level STEP

    # Determine the .bak path as seen by the SQL Server
    $sqlServer = $C.Server.Split('\')[0]   # strip instance name if present
    $localHost = $env:COMPUTERNAME

    if ($sqlServer -ieq $localHost -or $sqlServer -ieq 'localhost' -or $sqlServer -eq '.') {
        # Script is running ON the SQL Server -- use local path directly
        $bakOnServer = $LocalBakPath
        Write-Log "  SQL Server is local -- using path directly: $bakOnServer" -Level INFO
    } else {
        # Script is on a different machine -- copy .bak to SQL Server via admin share first
        $remoteTempUNC = "\\$sqlServer\C`$$\$SqlServerTempFolder"
        $bakOnServer   = "C:\$SqlServerTempFolder\MCMIMS.bak"

        Write-Log "  SQL Server is remote ($sqlServer) -- copying .bak via UNC..." -Level INFO
        if (-not (Test-Path $remoteTempUNC)) {
            New-Item -ItemType Directory -Path $remoteTempUNC -Force | Out-Null
        }
        Write-Log "  Copying: $LocalBakPath  ->  $remoteTempUNC" -Level INFO
        Copy-Item -Path $LocalBakPath -Destination "$remoteTempUNC\MCMIMS.bak" -Force
        Write-Log "  .bak file copied to SQL Server successfully." -Level SUCCESS
    }

    $conn = New-SqlConn -C $C -Db 'master'

    # Get logical file names from backup
    Write-Log "  Reading backup file list..." -Level INFO
    $fileList = Invoke-SqlQuery -Conn $conn -Sql "RESTORE FILELISTONLY FROM DISK = N'$bakOnServer'"
    if ($fileList.Rows.Count -eq 0) {
        throw "Could not read backup file list. Ensure SQL Server can access: $bakOnServer"
    }

    # Get current file locations so we restore to the SAME physical paths
    $currentFiles = $null
    try {
        $currentFiles = Invoke-SqlQuery -Conn $conn -Sql @"
SELECT name, physical_name, type_desc
FROM sys.master_files
WHERE database_id = DB_ID('$DbName')
"@
    } catch { }

    # Get SQL Server default data/log directories (fallback if DB doesn't exist yet)
    $defaults = Invoke-SqlQuery -Conn $conn -Sql @"
SELECT
    CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS NVARCHAR(512)) AS DataPath,
    CAST(SERVERPROPERTY('InstanceDefaultLogPath')  AS NVARCHAR(512)) AS LogPath
"@

    # Build MOVE clauses
    $moveClauses = @()
    foreach ($row in $fileList.Rows) {
        $logicalName = $row['LogicalName']
        $fileType    = $row['Type']    # D = data file, L = log file

        if ($currentFiles -and $currentFiles.Rows.Count -gt 0) {
            $typeDesc = if ($fileType -eq 'L') { 'LOG' } else { 'ROWS' }
            $match    = $currentFiles.Rows | Where-Object { $_.type_desc -eq $typeDesc } | Select-Object -First 1
            if ($match) {
                $targetPath = $match['physical_name']
            } else {
                $dir = if ($fileType -eq 'L') { $defaults.Rows[0]['LogPath'] } else { $defaults.Rows[0]['DataPath'] }
                $ext = if ($fileType -eq 'L') { '.ldf' } else { '.mdf' }
                $targetPath = "$dir$DbName$ext"
            }
        } else {
            $dir = if ($fileType -eq 'L') { $defaults.Rows[0]['LogPath'] } else { $defaults.Rows[0]['DataPath'] }
            $ext = if ($fileType -eq 'L') { '.ldf' } else { '.mdf' }
            $targetPath = "$dir$DbName$ext"
        }

        $moveClauses += "MOVE N'$logicalName' TO N'$targetPath'"
        Write-Log "    $logicalName  ->  $targetPath" -Level INFO
    }

    # Disconnect all existing sessions
    Write-Log "  Disconnecting existing sessions from [$DbName]..." -Level INFO
    try {
        Invoke-SqlNonQuery -Conn $conn -Sql @"
IF DB_ID('$DbName') IS NOT NULL
    ALTER DATABASE [$DbName] SET SINGLE_USER WITH ROLLBACK IMMEDIATE
"@ | Out-Null
    } catch {
        Write-Log "  Note: Could not set SINGLE_USER (DB may not exist yet): $_" -Level WARN
    }

    # Execute the restore
    $moveStr    = $moveClauses -join ",`n        "
    $restoreSql = @"
RESTORE DATABASE [$DbName]
FROM DISK = N'$bakOnServer'
WITH
    $moveStr,
    REPLACE,
    RECOVERY,
    STATS = 10
"@

    Write-Log "  Executing RESTORE DATABASE -- this may take several minutes..." -Level INFO
    Write-Log $restoreSql -Level INFO

    Invoke-SqlNonQuery -Conn $conn -Sql $restoreSql -Timeout 7200 | Out-Null
    $conn.Close()

    Write-Log "Database restore completed successfully." -Level SUCCESS
}

# =============================================================================
#  STEP 3: RE-APPLY SAVED PERMISSIONS (and fix orphaned users)
# =============================================================================
function Restore-DbPermissions {
    param([hashtable]$C, [string]$DbName, [string[]]$Stmts)

    if (-not $Stmts -or $Stmts.Count -eq 0) {
        Write-Log "No saved permissions to restore." -Level INFO
        return
    }

    Write-Log "Restoring $($Stmts.Count) permission statement(s) to [$DbName]..." -Level STEP
    $conn = New-SqlConn -C $C -Db $DbName

    # Fix orphaned users first (SID mismatch can occur when restoring from another server)
    Write-Log "  Checking for orphaned users..." -Level INFO
    $fixOrphanSql = @"
DECLARE @u NVARCHAR(256)
DECLARE c CURSOR LOCAL FAST_FORWARD FOR
    SELECT dp.name
    FROM sys.database_principals dp
    LEFT JOIN sys.server_principals sp ON dp.sid = sp.sid
    WHERE dp.type IN ('S','U')
      AND dp.name NOT IN ('dbo','guest','INFORMATION_SCHEMA','sys')
      AND dp.principal_id > 4
      AND dp.sid IS NOT NULL
      AND dp.sid <> 0x00
      AND sp.sid IS NULL
OPEN c
FETCH NEXT FROM c INTO @u
WHILE @@FETCH_STATUS = 0
BEGIN
    BEGIN TRY
        EXEC sp_change_users_login 'Auto_Fix', @u
    END TRY
    BEGIN CATCH
        -- Login may not exist on this server -- skip silently
    END CATCH
    FETCH NEXT FROM c INTO @u
END
CLOSE c
DEALLOCATE c
"@
    try { Invoke-SqlNonQuery -Conn $conn -Sql $fixOrphanSql | Out-Null }
    catch { Write-Log "  Orphan-fix warning: $_" -Level WARN }

    # Re-apply each saved statement
    $ok = 0; $skipped = 0
    foreach ($stmt in $Stmts) {
        if (-not $stmt -or $stmt.Trim() -eq '') { continue }
        try {
            Invoke-SqlNonQuery -Conn $conn -Sql $stmt | Out-Null
            $ok++
        } catch {
            Write-Log "  Skipped (already exists or login not found): $stmt" -Level WARN
            $skipped++
        }
    }

    $conn.Close()
    Write-Log "  Permissions -- Applied: $ok  |  Skipped: $skipped" -Level SUCCESS
}

# =============================================================================
#  STEP 4: DISTRIBUTE MIMS FILES TO TERMINAL SERVERS
# =============================================================================
function Copy-MimsFiles {
    param([string]$SourceDir, [string]$ServersFile, [string]$TargetShare)

    if (-not (Test-Path $SourceDir)) {
        Write-Log "MIMS source folder not found ($SourceDir) -- skipping file distribution." -Level WARN
        return
    }
    if (-not (Test-Path $ServersFile)) {
        Write-Log "servers.txt not found -- skipping file distribution." -Level WARN
        Write-Log "  To enable: add server hostnames (one per line) to $ServersFile" -Level INFO
        return
    }

    $servers = @(Get-Content $ServersFile |
        Where-Object { $_.Trim() -ne '' -and -not $_.TrimStart().StartsWith('#') } |
        ForEach-Object { $_.Trim() })

    if ($servers.Count -eq 0) {
        Write-Log "No servers listed in servers.txt -- skipping file distribution." -Level WARN
        return
    }

    $fileCount = (Get-ChildItem $SourceDir -Recurse -File).Count
    Write-Log "Distributing MIMS files to $($servers.Count) server(s) ($fileCount file(s))..." -Level STEP
    Write-Log "  Source: $SourceDir" -Level INFO

    foreach ($server in $servers) {
        $uncTarget = "\\$server\$TargetShare"
        Write-Log "  -> $server  ($uncTarget)" -Level INFO

        # Robocopy: built into Windows, no install needed
        #   /E   = copy subdirectories including empty ones
        #   /R:2 = retry twice on failure
        #   /W:5 = wait 5 seconds between retries
        #   /NP  = no progress percentage (cleaner log output)
        #   /NDL = don't log directory names
        $robocopyArgs = @(
            $SourceDir, $uncTarget,
            '/E', '/R:2', '/W:5', '/NP', '/NDL',
            "/LOG+:$LogFile"
        )
        & robocopy @robocopyArgs | Out-Null
        $rc = $LASTEXITCODE

        # Robocopy exit codes 0-7 mean success (various copy states)
        # Exit code 8+ indicates a genuine error
        if ($rc -lt 8) {
            Write-Log "    Copied to $server successfully (robocopy code: $rc)." -Level SUCCESS
        } else {
            Write-Log "    Copy to $server had errors (robocopy code: $rc). Check the log." -Level WARN
        }
    }
}

# =============================================================================
#  MAIN
# =============================================================================
try {
    $allFilesOk = Show-Banner

    if (-not $allFilesOk) {
        Write-Host ''
        Write-Host '  ERROR: One or more required files are MISSING.' -ForegroundColor Red
        Write-Host '  Resolve the issues shown above before running this tool.' -ForegroundColor Red
        Write-Host ''
        Read-Host '  Press Enter to exit'
        exit 1
    }

    Write-Host ''
    Write-Host '  WHAT THIS TOOL WILL DO:' -ForegroundColor Yellow
    Write-Host '    1.  Parse SQL credentials from MCMIMS.UDL'                  -ForegroundColor White
    Write-Host '    2.  Save all current database user permissions'              -ForegroundColor White
    Write-Host '    3.  Restore MCMIMS database from backup (WITH REPLACE)'      -ForegroundColor White
    Write-Host '    4.  Re-apply saved permissions & fix orphaned users'         -ForegroundColor White
    Write-Host '    5.  Copy MIMS files to terminal servers (if configured)'     -ForegroundColor White
    Write-Host ''
    Write-Host '  NOTE: The database will be briefly unavailable during restore.' -ForegroundColor DarkYellow
    Write-Host ''

    $confirm = Read-Host '  Type  YES  to proceed, or press Enter to cancel'
    if ($confirm -ine 'YES') {
        Write-Host '  Cancelled.' -ForegroundColor Yellow
        exit 0
    }

    Write-Host ''
    Write-Log ('=' * 60) -Level STEP
    Write-Log 'MIMS Update started' -Level STEP

    # -- Step 1: Parse UDL --------------------------------------------------
    Write-Log 'Step 1/4  Parsing SQL credentials from UDL...' -Level STEP
    $creds = Parse-UDL -UdlPath $UdlFile
    Write-Log "  Server: $($creds.Server) | Database: $($creds.Database) | User: $($creds.UserId)" -Level INFO

    # -- Step 2: Save permissions -------------------------------------------
    Write-Log 'Step 2/4  Saving current user permissions...' -Level STEP
    $savedPerms = Backup-DbPermissions -C $creds -DbName $creds.Database

    # -- Step 3: Restore database -------------------------------------------
    Write-Log 'Step 3/4  Restoring database from backup...' -Level STEP
    Restore-MimsDatabase -C $creds -DbName $creds.Database -LocalBakPath $BakFile

    # -- Step 4: Restore permissions ----------------------------------------
    Write-Log 'Step 4/4  Re-applying user permissions...' -Level STEP
    Restore-DbPermissions -C $creds -DbName $creds.Database -Stmts $savedPerms

    # -- Step 5: File distribution (runs if D:\MIMS\MIMS and servers.txt exist)
    Write-Log 'Step 5    Distributing MIMS files to terminal servers...' -Level STEP
    Copy-MimsFiles -SourceDir $MimsSourceDir -ServersFile $ServersFile -TargetShare $RemoteTargetShare

    # -- Done ---------------------------------------------------------------
    $elapsed = [math]::Round(((Get-Date) - $ScriptStart).TotalMinutes, 1)
    Write-Host ''
    Write-Host ('=' * 72) -ForegroundColor DarkCyan
    Write-Log "MIMS Update completed successfully in $elapsed minute(s)." -Level SUCCESS
    Write-Host "  Log saved to: $LogFile" -ForegroundColor DarkGray
    Write-Host ('=' * 72) -ForegroundColor DarkCyan
    Write-Host ''
    Read-Host '  Press Enter to exit'
    exit 0
}
catch {
    Write-Log "FATAL ERROR: $_" -Level ERROR
    Write-Log $_.ScriptStackTrace -Level ERROR
    Write-Host ''
    Write-Host "  A fatal error stopped the update. Check the log:" -ForegroundColor Red
    Write-Host "  $LogFile" -ForegroundColor Yellow
    Write-Host ''
    Read-Host '  Press Enter to exit'
    exit 1
}
