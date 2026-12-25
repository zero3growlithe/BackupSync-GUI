#requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory=$true,Position=0)][string]$Source,
    [switch]$SyncOnly,[switch]$Preview,[switch]$RebuildBaseline,[switch]$Rehash,[switch]$SkipPreSync,
    [string]$ProgressFile='',[int]$Workers=0)
$engine=Join-Path $PSScriptRoot 'BackupSync.ps1'
$powershell=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$script:EngineExitCode=0
function InvokeEngine([string[]]$ExtraArguments=@()) {
    $arguments=@('-NoProfile','-ExecutionPolicy','Bypass','-File',$engine,'-Source',$Source)+$ExtraArguments
    # Every engine call of this launch writes the same progress file, so the front-end can follow the whole
    # sequence (pre-launch sync, then the sync after the application closes) without caring which call it is.
    if ($ProgressFile) { $arguments+=@('-ProgressFile',$ProgressFile) }
    # -Workers is only passed on when it was given: without it the engine reads "# Workers: N" from
    # backup_setup.txt, and a zero would be read as "use the marker".
    if ($Workers -gt 0) { $arguments+=@('-Workers',$Workers) }
    & $powershell @arguments
    $script:EngineExitCode=$LASTEXITCODE
}
# A run started by hand (Sync only, preview, rebuild) is not a run after closing the application, so the
# delay from backup_setup.txt does not apply to it. Only the sync at the end of the launcher waits.
if ($SyncOnly -or $Preview -or $RebuildBaseline -or $Rehash) {
    $arguments=New-Object 'Collections.Generic.List[string]'
    foreach ($name in @('SyncOnly','Preview','RebuildBaseline','Rehash')) { if ((Get-Variable -Name $name -ValueOnly)) { $arguments.Add('-' + $name) } }
    $arguments.Add('-SkipDelay')
    InvokeEngine $arguments.ToArray()
    $result=$script:EngineExitCode
    if ($result -ne 0) { $null=Read-Host 'Sync failed. Press Enter to close' }
    exit $result
}

# "-SkipPreSync" launches the application right away and leaves the whole sync to the run after it
# closes. The same choice can be stored per configuration with a "# Launch: sync on close" line, so
# every shortcut honours it without arguments.
$syncOnCloseOnly=$SkipPreSync.IsPresent
if (-not $syncOnCloseOnly) {
    $setupFile=Join-Path $Source 'backup_setup.txt'
    if (Test-Path -LiteralPath $setupFile -PathType Leaf) {
        foreach ($line in @(Get-Content -LiteralPath $setupFile -Encoding UTF8)) {
            if ($line -match '^\s*#\s*Launch:\s*sync\s+on\s+close') { $syncOnCloseOnly=$true; break }
        }
    }
}

if ($syncOnCloseOnly) {
    Write-Host 'Launching without a pre-launch sync; the folder synchronizes when the application closes.'
} else {
    Write-Host 'Checking for updates before launch...'
    InvokeEngine @('-SyncOnly','-SkipDelay')
    $preLaunchResult=$script:EngineExitCode
    if ($preLaunchResult -eq 2) {
        Write-Host 'Backup destination is unavailable. Launching the application without a pre-launch sync.' -ForegroundColor Yellow
    } elseif ($preLaunchResult -ne 0) {
        $null=Read-Host 'Pre-launch sync failed. Press Enter to close without launching the application'
        exit $preLaunchResult
    }
}

InvokeEngine @('-LaunchOnly')
$launchResult=$script:EngineExitCode
if ($launchResult -eq 3) { exit 0 }
if ($launchResult -ne 0) {
    $null=Read-Host 'Application launch failed. Press Enter to close'
    exit $launchResult
}

while ($true) {
    Write-Host 'Application closed. Synchronizing changes...'
    # The delay from backup_setup.txt applies here and nowhere else: it gives the application time to
    # finish writing before the folder is compared.
    InvokeEngine @('-SyncOnly')
    $postLaunchResult=$script:EngineExitCode
    if ($postLaunchResult -eq 0) { exit 0 }
    if ($postLaunchResult -ne 2) {
        $null=Read-Host 'Post-launch sync failed. Press Enter to close'
        exit $postLaunchResult
    }
    $choice=(Read-Host 'Backup destination is still unavailable. Press Enter to close, or R to retry sync').Trim()
    if ($choice -ine 'R') { exit 2 }
}
