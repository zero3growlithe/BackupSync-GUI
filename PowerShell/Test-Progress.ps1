#requires -Version 5.1
# Checks for progress reporting: the two bars the engine draws, and the -ProgressFile a window without a
# console of its own follows instead. Isolated folders under TEMP; no user files are touched.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'BackupSync.Common.ps1')
$script:Root=Join-Path $env:TEMP ('BackupSync-progress-tests-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $script:Root
$script:Passed=0
$script:HostExe=Join-Path $PSHOME $(if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell.exe' })
if (-not (Test-Path -LiteralPath $script:HostExe)) { throw "Cannot find the PowerShell host at $script:HostExe" }
function Assert($Condition,[string]$Message) {
    if (-not $Condition) { throw "FAILED: $Message" }
    $script:Passed++; Write-Host "PASS: $Message"
}
function AssertEqual($Expected,$Actual,[string]$Message) {
    if ($Expected -ne $Actual) { throw "FAILED: $Message (expected '$Expected', got '$Actual')" }
    $script:Passed++; Write-Host "PASS: $Message"
}
function NewBytes([string]$Path,[int]$Count) {
    $buffer=New-Object 'byte[]' $Count
    (New-Object Random 12345).NextBytes($buffer)
    [IO.File]::WriteAllBytes($Path,$buffer)
}
function ReadProgress([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { throw "no progress file at $Path" }
    Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
}

# ── 1. The numbers a person reads ──────────────────────────────────────
AssertEqual '512 B' (Format-TransferSize 512) 'Sizes below a kilobyte are bytes'
AssertEqual '2 KB' (Format-TransferSize 2048) 'Kilobytes carry no decimals'
AssertEqual '1.5 MB' (Format-TransferSize 1572864) 'Megabytes carry one decimal'
AssertEqual '2.0 GB' (Format-TransferSize 2147483648) 'Gigabytes carry one decimal'
AssertEqual 'less than a second' (Format-Duration 0.4) 'Sub-second remainders are named, not rounded to zero'
AssertEqual '30 s' (Format-Duration 30) 'Seconds up to a minute and a half'
AssertEqual '2 min' (Format-Duration 120) 'Minutes up to an hour and a half'
AssertEqual '2.0 h' (Format-Duration 7200) 'Hours beyond that'
AssertEqual 0 (Get-TransferRate 0 5) 'A rate needs bytes'
AssertEqual 0 (Get-TransferRate 100 0) 'A rate needs time'
AssertEqual 50 (Get-TransferRate 100 2) 'The rate is bytes per second'

# ── 2. Copying through the buffer the bar needs ────────────────────────
$source=Join-Path $script:Root 'source.bin'
$target=Join-Path $script:Root 'target.bin'
$small=Join-Path $script:Root 'small.bin'
$smallCopy=Join-Path $script:Root 'small-copy.bin'
$empty=Join-Path $script:Root 'empty.bin'
NewBytes $source (9*1024*1024)
NewBytes $small 4096
[IO.File]::WriteAllBytes($empty,(New-Object 'byte[]' 0))
$progressFile=Join-Path $script:Root 'progress.json'
$script:SyncProgressFile=$progressFile
$script:SyncProgressCopyThreshold=0
$copiedHash=CopyFileWithProgress $source $target 'source.bin'
AssertEqual (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash 'A buffered copy produces the same bytes as the source'
AssertEqual (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash $copiedHash 'A buffered copy returns the hash of the bytes it wrote, so nobody has to read them again'
AssertEqual (Get-Item -LiteralPath $source).Length (Get-Item -LiteralPath $target).Length 'A buffered copy produces the same length'
$snapshot=ReadProgress $progressFile
AssertEqual 'source.bin' $snapshot.Current 'The progress file names the file being copied'
AssertEqual 100 $snapshot.FilePercent 'A finished copy leaves the per-file bar at 100'
AssertEqual (Get-Item -LiteralPath $source).Length $snapshot.FileTotalBytes 'The progress file carries the file size'
$script:SyncProgressCopyThreshold=8MB
CopyFileWithProgress $small $smallCopy 'small.bin'
AssertEqual (Get-FileHash -LiteralPath $small -Algorithm SHA256).Hash (Get-FileHash -LiteralPath $smallCopy -Algorithm SHA256).Hash 'Below the threshold the native copy is used and still matches'

# ── 3. Hashing that reports while it reads ──────────────────────────────
$script:SyncProgressCopyThreshold=0
$buffered=Get-ContentHash $source 'source.bin' 'Reading'
$script:SyncProgressCopyThreshold=8MB
$native=Get-ContentHash $source 'source.bin' 'Reading'
AssertEqual (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash $buffered 'The buffered hash is the file hash'
AssertEqual $buffered $native 'Both hash paths agree'
AssertEqual (Get-FileHash -LiteralPath $empty -Algorithm SHA256).Hash (Get-ContentHash $empty 'empty.bin' 'Reading') 'An empty file hashes like Get-FileHash'

# ── 4. The scan that decides every direction ───────────────────────────
$tree=Join-Path $script:Root 'tree'
$null=New-Item -ItemType Directory -Path $tree -Force
[IO.File]::Copy($source,(Join-Path $tree 'big.bin'))
NewBytes (Join-Path $tree 'little.bin') 1000
$first=Snapshot $tree
AssertEqual (Get-FileHash -LiteralPath (Join-Path $tree 'big.bin') -Algorithm SHA256).Hash $first.Files['big.bin'].Hash 'A scan hashes a large file correctly while reporting'
$second=Snapshot $tree $first.Files
AssertEqual $first.Files['big.bin'].Hash $second.Files['big.bin'].Hash 'A second scan reuses the recorded hash'

# ── 5. Shutting the bars down ───────────────────────────────────────────
Clear-SyncProgress 'done' 'Finished'
$snapshot=ReadProgress $progressFile
AssertEqual 'done' $snapshot.Kind 'Clearing leaves "done" in the progress file'
AssertEqual '' $snapshot.Current 'Clearing forgets the file that was being copied'

# ── 6. A real sync writes the file a window can follow ──────────────────
$pairSource=Join-Path $script:Root 'pair\source'
$pairDestination=Join-Path $script:Root 'pair\destination'
$null=New-Item -ItemType Directory -Path $pairSource,$pairDestination -Force
NewBytes (Join-Path $pairSource 'large.bin') (9*1024*1024)
[IO.File]::WriteAllText((Join-Path $pairSource 'small.txt'),'small')
[IO.File]::WriteAllLines((Join-Path $pairSource 'backup_setup.txt'),[string[]]@($pairDestination,'','0'))
$engineProgress=Join-Path $script:Root 'engine-progress.json'
$arguments=@('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $PSScriptRoot 'BackupSync.ps1'),
    '-Source',$pairSource,'-SyncOnly','-SkipDelay','-ProgressFile',$engineProgress)
$output=('' | & $script:HostExe @arguments 2>&1 | Out-String)
Assert ($LASTEXITCODE -eq 0) 'A sync given -ProgressFile still succeeds'
$snapshot=ReadProgress $engineProgress
AssertEqual 'done' $snapshot.Kind 'The sync leaves "done" in the progress file when it finishes'
AssertEqual 100 $snapshot.Percent 'The finished run reads 100 percent'
AssertEqual $snapshot.FileCount $snapshot.Files 'Every operation of the finished run is counted'
Assert ($snapshot.TotalBytes -ge (9*1024*1024)) 'The run counted the bytes it moved'
AssertEqual (Get-FileHash -LiteralPath (Join-Path $pairSource 'large.bin') -Algorithm SHA256).Hash (Get-FileHash -LiteralPath (Join-Path $pairDestination 'large.bin') -Algorithm SHA256).Hash 'The file the bar was following arrived intact'

# The closing scan records the hash the copy produced instead of reading both files again, so that recorded
# value has to be the real one: if it were wrong, the next run would copy the same bytes over again.
$baseline=Get-Content -LiteralPath (Join-Path $pairSource 'backup_version.txt') -Raw -Encoding UTF8 | ConvertFrom-Json
$recorded=$baseline.Files.PSObject.Properties['large.bin'].Value.Hash
AssertEqual (Get-FileHash -LiteralPath (Join-Path $pairDestination 'large.bin') -Algorithm SHA256).Hash $recorded 'The baseline keeps the hash the copy itself produced'
$output=('' | & $script:HostExe @arguments 2>&1 | Out-String)
Assert ($LASTEXITCODE -eq 0 -and $output -match '0 file operations') 'A second sync of the same pair, which only compares metadata, copies nothing'
$snapshot=ReadProgress $engineProgress
AssertEqual 'done' $snapshot.Kind 'The second sync leaves "done" in the progress file too'

# ── 7. The first copy reports the same way ──────────────────────────────
$copySource=Join-Path $script:Root 'copy\source'
$copyDestination=Join-Path $script:Root 'copy\destination'
$null=New-Item -ItemType Directory -Path $copySource,$copyDestination -Force
NewBytes (Join-Path $copySource 'payload.bin') (9*1024*1024)
$copyProgress=Join-Path $script:Root 'copy-progress.json'
$arguments=@('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $PSScriptRoot 'New-SyncCopy.ps1'),
    '-Source',$copySource,'-Destination',$copyDestination,'-CopyAll','-ProgressFile',$copyProgress)
$null=& $script:HostExe @arguments 2>&1
Assert ($LASTEXITCODE -eq 0) 'A first copy given -ProgressFile still succeeds'
$snapshot=ReadProgress $copyProgress
AssertEqual 'done' $snapshot.Kind 'The first copy leaves "done" in the progress file'
AssertEqual 100 $snapshot.Percent 'The finished copy reads 100 percent'
AssertEqual 1 $snapshot.FileCount 'The copy counted its one file'
AssertEqual (Get-FileHash -LiteralPath (Join-Path $copySource 'payload.bin') -Algorithm SHA256).Hash (Get-FileHash -LiteralPath (Join-Path $copyDestination 'payload.bin') -Algorithm SHA256).Hash 'The copied file matches the source'

Write-Host ''
Write-Host "$($script:Passed) checks passed. Fixtures: $script:Root"
exit 0
