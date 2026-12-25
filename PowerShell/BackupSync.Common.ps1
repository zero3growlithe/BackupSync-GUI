#requires -Version 5.1
# Shared filtering, verified copying, recovery and initialization helpers.
function Ask([string]$Message,[string[]]$Choices) {
    while ($true) {
        $reply=(Read-Host "$Message [$($Choices -join '/')]").Trim().ToUpperInvariant()
        if ($Choices -contains $reply) { return $reply }
    }
}
function FullPath([string]$Path) { [IO.Path]::GetFullPath($Path).TrimEnd('\','/') }
# ── Progress ─────────────────────────────────────────────────────────────
# Write-Progress draws a real bar in the console window the sync runs in, and does nothing at all when the
# host has no user interface, so these can be called unconditionally. Two bars are used: id 1 for the whole
# run (how many files are left) and id 2 for the file being copied right now (how many bytes are left, which
# is what a big file over a slow network actually needs). id 3 reports the scanning passes.
#
# -ProgressFile additionally writes the same numbers as one JSON line, for a caller that has no console of
# its own (the GUI's "sync all" window) to poll. Empty means "draw the bars and nothing else".
$script:SyncProgressEnabled=$true
$script:SyncProgressFile=''
$script:SyncProgressSnapshot=@{Kind='idle'; Status=''; Percent=0; Files=0; FileCount=0; Bytes=[long]0; TotalBytes=[long]0;
    Current=''; FilePercent=0; FileBytes=[long]0; FileTotalBytes=[long]0; UpdatedUtc=''}
$script:SyncProgressFileWrittenAt=[DateTime]::MinValue

# Anything at or above this size is copied and verified through a buffer so the bar can move. Below it the
# native copy and Get-FileHash are faster than a managed loop and finish before a bar would be noticed.
$script:SyncProgressCopyThreshold=8MB
$script:SyncProgressBufferSize=4MB
# The "Copied <path> -> <to>" line comes from the thread that owns the console. A parallel copy silences it
# here and prints the same line itself, because a worker's Write-Host has nowhere to go.
$script:SyncCopyLog=$true

function Format-TransferSize([double]$Bytes) {
    if ($Bytes -ge 1GB) { '{0:0.0} GB' -f ($Bytes/1GB) }
    elseif ($Bytes -ge 1MB) { '{0:0.0} MB' -f ($Bytes/1MB) }
    elseif ($Bytes -ge 1KB) { '{0:0} KB' -f ($Bytes/1KB) }
    else { '{0:0} B' -f $Bytes }
}
function Format-Duration([double]$Seconds) {
    if ($Seconds -lt 1) { 'less than a second' }
    elseif ($Seconds -lt 90) { '{0:0} s' -f [Math]::Round($Seconds) }
    elseif ($Seconds -lt 5400) { '{0:0} min' -f [Math]::Round($Seconds/60) }
    else { '{0:0.0} h' -f ($Seconds/3600) }
}
# Bytes per second, or 0 while there is nothing to divide yet.
function Get-TransferRate([long]$Bytes,[double]$Seconds) {
    if ($Seconds -le 0 -or $Bytes -le 0) { return 0 }
    $Bytes/$Seconds
}
# Writes one line of JSON at most every 300 ms: a poller three times a second needs no more, and the file is
# read by another process that must never see it half written.
function Write-ProgressFileIfDue {
    if (-not $script:SyncProgressFile) { return }
    $now=[DateTime]::UtcNow
    if (($now-$script:SyncProgressFileWrittenAt).TotalMilliseconds -lt 300) { return }
    $script:SyncProgressFileWrittenAt=$now
    $script:SyncProgressSnapshot['UpdatedUtc']=$now.ToString('o')
    try {
        $json=$script:SyncProgressSnapshot | ConvertTo-Json -Compress
        [IO.File]::WriteAllText($script:SyncProgressFile,$json,(New-Object Text.UTF8Encoding($false)))
    } catch {
        # A reader holding the file open must never stop a sync; the console bars still work.
    }
}
function Write-SyncProgress {
    param([string]$Status,[int]$Percent=-1,[int]$Id=1,[int]$ParentId=0,[string]$Activity='Backup sync',
        [long]$Bytes=-1,[long]$TotalBytes=-1,[int]$Files=-1,[int]$FileCount=-1,[string]$Current='',
        [long]$FileBytes=-1,[long]$FileTotalBytes=-1,[int]$FilePercent=-1,[switch]$Force)
    if ($script:SyncProgressEnabled) {
        $progress=@{Id=$Id; Activity=$Activity; Status=$Status}
        if ($Percent -ge 0) { $progress['PercentComplete']=[Math]::Min(100,[Math]::Max(0,$Percent)) }
        if ($ParentId -gt 0) { $progress['ParentId']=$ParentId }
        Write-Progress @progress
    }
    $snapshot=$script:SyncProgressSnapshot
    $snapshot['Kind']='run'
    $snapshot['Status']=$Status
    if ($Percent -ge 0) { $snapshot['Percent']=$Percent }
    if ($Bytes -ge 0) { $snapshot['Bytes']=$Bytes }
    if ($TotalBytes -ge 0) { $snapshot['TotalBytes']=$TotalBytes }
    if ($Files -ge 0) { $snapshot['Files']=$Files }
    if ($FileCount -ge 0) { $snapshot['FileCount']=$FileCount }
    if ($Current) { $snapshot['Current']=$Current }
    if ($FileBytes -ge 0) { $snapshot['FileBytes']=$FileBytes }
    if ($FileTotalBytes -ge 0) { $snapshot['FileTotalBytes']=$FileTotalBytes }
    if ($FilePercent -ge 0) { $snapshot['FilePercent']=$FilePercent }
    # The file write is throttled to 300 ms, so the last update of a quick copy would otherwise be the one
    # from a third of the way in. A caller that knows it is finished passes -Force.
    if ($Force) { $script:SyncProgressFileWrittenAt=[DateTime]::MinValue }
    Write-ProgressFileIfDue
}
# Empties the bars and leaves "done" (or "failed") in the progress file. Call it on every exit path, or a bar
# hangs around on top of the closing message.
function Clear-SyncProgress([string]$Kind='done',[string]$Status='Finished') {
    if ($script:SyncProgressEnabled) {
        Write-Progress -Id 2 -Activity 'Copying files' -Completed
        Write-Progress -Id 3 -Activity 'Scanning files' -Completed
        Write-Progress -Id 1 -Activity 'Backup sync' -Completed
    }
    $script:SyncProgressSnapshot['Kind']=$Kind
    $script:SyncProgressSnapshot['Status']=$Status
    $script:SyncProgressSnapshot['Current']=''
    $script:SyncProgressSnapshot['FilePercent']=0
    $script:SyncProgressFileWrittenAt=[DateTime]::MinValue
    Write-ProgressFileIfDue
}
# Copies one file and returns the SHA256 of the bytes it moved, or $null below the threshold (where the
# native copy is used and the caller hashes the result itself). Hashing on the way through means the source
# is read once for both jobs - copying it and proving it was the file the scan approved.
# -AlwaysHash takes the buffered path for every size, which is how a first copy gets the hash of the bytes it
# copied without reading the source a second time. The buffer shrinks to the file: a 20 KB file used to allocate
# the full 4 MB, and a fresh copy is mostly such files.
function CopyFileWithProgress([string]$From,[string]$To,[string]$Relative,[switch]$AlwaysHash) {
    $total=(Get-Item -LiteralPath $From -Force).Length
    if (-not $AlwaysHash -and $total -lt $script:SyncProgressCopyThreshold) { [IO.File]::Copy($From,$To,$false); return $null }
    $buffer=New-Object 'byte[]' ([int][Math]::Min([long]$script:SyncProgressBufferSize,[Math]::Max([long]65536,$total)))
    $source=$null; $target=$null; $copied=[long]0
    $sha=[Security.Cryptography.SHA256]::Create()
    $clock=[Diagnostics.Stopwatch]::StartNew()
    $lastWrite=[long]-1000
    try {
        $source=[IO.File]::Open($From,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        $target=[IO.File]::Open($To,[IO.FileMode]::Create,[IO.FileAccess]::Write,[IO.FileShare]::None)
        while ($true) {
            $read=$source.Read($buffer,0,$buffer.Length)
            if ($read -le 0) { break }
            $null=$sha.TransformBlock($buffer,0,$read,$buffer,0)
            $target.Write($buffer,0,$read)
            $copied+=$read
            if ($copied -ge $total -or $clock.ElapsedMilliseconds-$lastWrite -ge 250) {
                $lastWrite=$clock.ElapsedMilliseconds
                $percent=if ($total -gt 0) { [int](100*$copied/$total) } else { 100 }
                $rate=Get-TransferRate $copied $clock.Elapsed.TotalSeconds
                $remaining=if ($rate -gt 0) { ($total-$copied)/$rate } else { 0 }
                $status='{0}: {1} of {2} ({3}%), {4}/s' -f
                    $Relative,(Format-TransferSize $copied),(Format-TransferSize $total),$percent,(Format-TransferSize $rate)
                # Below a second the estimate is noise; the bar itself says everything left to say.
                if ($remaining -ge 1) { $status+=', about {0} left' -f (Format-Duration $remaining) }
                Write-SyncProgress -Id 2 -ParentId 1 -Activity 'Copying files' -Status $status -Percent $percent `
                    -Current $Relative -FileBytes $copied -FileTotalBytes $total -FilePercent $percent
            }
        }
        # The verification that follows reads this file back; unflushed data would be read as zeroes. A small
        # file only has to reach the OS - the read-back is served from the page cache either way, exactly as it
        # was when a small file went through [IO.File]::Copy - so the disk sync stays on the big files that paid
        # for it before. Flushing every small file to the platter would cost more than the read it saves.
        if ($AlwaysHash -and $total -lt $script:SyncProgressCopyThreshold) { $target.Flush() } else { $target.Flush($true) }
        $null=$sha.TransformFinalBlock($buffer,0,0)
        $hash=([BitConverter]::ToString($sha.Hash)).Replace('-','')
        Write-SyncProgress -Id 2 -ParentId 1 -Activity 'Copying files' -Percent 100 `
            -Status ('{0}: copied {1}' -f $Relative,(Format-TransferSize $total)) `
            -Current $Relative -FileBytes $total -FileTotalBytes $total -FilePercent 100 -Force
        $hash
    } finally {
        if ($null -ne $target) { $target.Dispose() }
        if ($null -ne $source) { $source.Dispose() }
        $sha.Dispose()
    }
}
# SHA256 of a file, reported byte by byte while it is read. Below the threshold it is simply Get-FileHash:
# the same hash, without the managed loop.
function Get-ContentHash([string]$Path,[string]$Relative,[string]$Phase='Reading') {
    $total=(Get-Item -LiteralPath $Path -Force).Length
    if ($total -lt $script:SyncProgressCopyThreshold) { return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash }
    $sha=[Security.Cryptography.SHA256]::Create()
    $buffer=New-Object 'byte[]' $script:SyncProgressBufferSize
    $stream=$null; $done=[long]0
    $clock=[Diagnostics.Stopwatch]::StartNew()
    $lastWrite=[long]-1000
    try {
        $stream=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        while ($true) {
            $read=$stream.Read($buffer,0,$buffer.Length)
            if ($read -le 0) { break }
            $null=$sha.TransformBlock($buffer,0,$read,$buffer,0)
            $done+=$read
            if ($done -ge $total -or $clock.ElapsedMilliseconds-$lastWrite -ge 250) {
                $lastWrite=$clock.ElapsedMilliseconds
                $percent=if ($total -gt 0) { [int](100*$done/$total) } else { 100 }
                $rate=Get-TransferRate $done $clock.Elapsed.TotalSeconds
                $remaining=if ($rate -gt 0) { ($total-$done)/$rate } else { 0 }
                $status='{0}: {1} {2} of {3} ({4}%)' -f
                    $Relative,$Phase.ToLowerInvariant(),(Format-TransferSize $done),(Format-TransferSize $total),$percent
                if ($remaining -ge 1) { $status+=', about {0} left' -f (Format-Duration $remaining) }
                Write-SyncProgress -Id 2 -ParentId 1 -Activity $Phase -Status $status -Percent $percent `
                    -Current $Relative -FileBytes $done -FileTotalBytes $total -FilePercent $percent
            }
        }
        $null=$sha.TransformFinalBlock($buffer,0,0)
        Write-SyncProgress -Id 2 -ParentId 1 -Activity $Phase -Percent 100 `
            -Status ('{0}: {1} {2}' -f $Relative,$Phase.ToLowerInvariant(),(Format-TransferSize $total)) `
            -Current $Relative -FileBytes $total -FileTotalBytes $total -FilePercent 100 -Force
        ([BitConverter]::ToString($sha.Hash)).Replace('-','')
    } finally {
        if ($null -ne $stream) { $stream.Dispose() }
        $sha.Dispose()
    }
}
function Reserved([string]$Path) {
    $parts=$Path -split '/'
    ($parts[0] -in @('backup_setup.txt','backup_init.txt','backup_version.txt','create_copy_setup.txt','.backup_sync_recovery','.backup_sync.lock') -or
        $parts[-1] -like '*.backup-sync.lnk' -or $parts[-1] -like '.backup-sync-tmp-*')
}
# Rules from SetSelectionRules. '$' rules mark files the destination keeps as a link to the source.
$script:Includes=@(); $script:Excludes=@(); $script:LinkRules=@()
function Glob([string]$Pattern) {
    $regex=''
    for ($i=0; $i -lt $Pattern.Length; $i++) {
        $c=$Pattern[$i]
        if ($c -eq '*') {
            if ($i+1 -lt $Pattern.Length -and $Pattern[$i+1] -eq '*') {
                $i++
                if ($i+1 -lt $Pattern.Length -and $Pattern[$i+1] -eq '/') { $regex+='(?:.*/)?'; $i++ }
                else { $regex+='.*' }
            } else { $regex+='[^/]*' }
        } elseif ($c -eq '?') { $regex+='[^/]' }
        else { $regex += [regex]::Escape([string]$c) }
    }
    $regex
}
function Matches([string]$Path,[string]$Pattern) {
    $prefix=if ($Pattern.Contains('/')) { '^' } else { '(?:^|/)' }
    $Path -match ($prefix+(Glob $Pattern)+'(?:/.*)?$')
}
function IsLinked([string]$Path) {
    foreach ($pattern in $script:LinkRules) { if (Matches $Path $pattern) { return $true } }
    return $false
}
function Selected([string]$Path) {
    if (Reserved $Path) { return $false }
    # A '$' rule means "the destination holds a link to this file", so the file itself never syncs as content.
    if (IsLinked $Path) { return $false }
    $yes=$script:Includes.Count -eq 0
    foreach ($pattern in $script:Includes) { if (Matches $Path $pattern) { $yes=$true; break } }
    if (-not $yes) { return $false }
    foreach ($pattern in $script:Excludes) { if (Matches $Path $pattern) { return $false } }
    return $true
}
# The literal leading folders of a rule: '+src/app/**' -> 'src/app', '+*.zip' -> ''. A wildcard in the
# first segment (or a rule without a slash, which matches at any depth) means no folder can be ruled out.
function LiteralPrefix([string]$Pattern) {
    if (-not $Pattern.Contains('/')) { return '' }
    $literal=New-Object 'Collections.Generic.List[string]'
    foreach ($segment in ($Pattern -split '/')) {
        if ($segment.Contains('*') -or $segment.Contains('?')) { break }
        $literal.Add($segment)
    }
    $literal -join '/'
}
# True when a selected path could live under (or at) this path, so the snapshot only walks what the rules
# reach. A filter that names one folder inside a large tree then costs that folder, not the tree. Also
# decides whether a link is worth an error: a junction nothing selects is simply ignored.
function Descendable([string]$Relative) {
    foreach ($pattern in $script:Excludes) { if (Matches $Relative $pattern) { return $false } }
    if ($script:Includes.Count -eq 0) { return $true }
    foreach ($pattern in $script:Includes) {
        $prefix=LiteralPrefix $pattern
        if ($prefix -eq '') { return $true }
        if ($Relative -eq $prefix) { return $true }
        if ($Relative.StartsWith($prefix+'/',[StringComparison]::OrdinalIgnoreCase)) { return $true }
        if ($prefix.StartsWith($Relative+'/',[StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    return $false
}
function LocalPath([string]$Root,[string]$Relative) {
    $p=FullPath (Join-Path $Root $Relative.Replace('/','\'))
    if (-not $p.StartsWith($Root+'\',[StringComparison]::OrdinalIgnoreCase)) { throw "Unsafe relative path: $Relative" }
    $p
}
# ── What Windows can represent ───────────────────────────────────────────
$script:ForbiddenNameCharacters = [char[]]@('<', '>', ':', '"', '|', '?', '*')

# '' when the path works on Windows, otherwise the reason it does not. The destination path is longer
# than the source path whenever the copy root sits deeper, so a path that works in the source can still
# be too long once it is written to the destination.
function Test-CopyablePath([string]$Relative, [string]$SourceRoot, [string]$DestinationRoot) {
    foreach ($segment in $Relative.Split('/')) {
        if ($segment.Length -eq 0) { continue }
        foreach ($character in $script:ForbiddenNameCharacters) {
            if ($segment.IndexOf($character) -ge 0) {
                return ("the name '{0}' contains '{1}', which Windows does not allow in a file or folder name" -f $segment, $character)
            }
        }
        foreach ($character in $segment.ToCharArray()) {
            if ([int]$character -lt 32) { return ("the name '{0}' contains a control character" -f $segment) }
        }
        if ($segment.EndsWith('.')) { return ("the name '{0}' ends with a dot, which Windows drops" -f $segment) }
        if ($segment.EndsWith(' ')) { return ("the name '{0}' ends with a space, which Windows drops" -f $segment) }
        if ($segment.Length -gt 255) { return ("the name '{0}' is longer than the 255 characters Windows allows" -f $segment) }
        if ($segment -match '^(?i)(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)') { return ("the name '{0}' is reserved by Windows" -f $segment) }
    }
    # Only the lengths matter here, and '/' becomes '\' one for one, so no path is resolved.
    $destinationLength = $DestinationRoot.Length + 1 + $Relative.Length
    if ($destinationLength -ge 260) {
        return ("the destination path is {0} characters long, and Windows allows 259 without long-path support (the source path is {1})" -f $destinationLength, ($SourceRoot.Length + 1 + $Relative.Length))
    }
    return ''
}

function Snapshot([string]$Root,[hashtable]$Cache=$null) {
    $files=@{}; $dirs=@{}; $stack=New-Object 'Collections.Generic.Stack[string]'
    $stack.Push($Root)
    # Only files whose metadata changed are read; the counters say how much that is, because a single
    # changed 4 GB file is invisible for minutes otherwise.
    $hashedFiles=0; $hashedBytes=[long]0
    $scanClock=[Diagnostics.Stopwatch]::StartNew(); $lastScanWrite=[long]-1000
    while ($stack.Count -gt 0) {
        foreach ($item in @(Get-ChildItem -LiteralPath $stack.Pop() -Force -ErrorAction Stop)) {
            $rel=$item.FullName.Substring($Root.Length+1).Replace('\','/')
            if (Reserved $rel) { continue }
            # Nothing a rule cannot reach is examined at all: not descended into, not hashed, and a link
            # sitting there is not an error either.
            if (-not (Descendable $rel)) { continue }
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                # Expected where a '$' rule put a link; any other link is still a hard stop.
                if (IsLinked $rel) { continue }
                throw "Link/junction encountered: $($item.FullName). Move it outside this sync tree."
            }
            if ($item.PSIsContainer) {
                # A '$' rule on the folder itself means the destination holds one link for the whole tree,
                # so its contents are neither compared nor walked.
                if (IsLinked $rel) { continue }
                $stack.Push($item.FullName)
                if (Selected $rel) { $dirs[$rel]=$true }
            } elseif (Selected $rel) {
                $length=$item.Length; $modified=$item.LastWriteTimeUtc
                $known=$null
                if ($null -ne $Cache) { $known=$Cache[$rel] }
                if ($null -ne $known -and $known.Length -eq $length -and $known.Modified -eq $modified.ToString('o')) {
                    # Same length and same write time as a hash we already recorded: the file is not read at all.
                    # Hashes still decide every direction; metadata only decides whether a read is needed.
                    $files[$rel]=$known
                } else {
                    $before=Get-Item -LiteralPath $item.FullName -Force
                    $hash=(Get-ContentHash $item.FullName $rel 'Reading')
                    $after=Get-Item -LiteralPath $item.FullName -Force
                    $hashedFiles++; $hashedBytes+=$length
                    if ($scanClock.ElapsedMilliseconds-$lastScanWrite -ge 500) {
                        $lastScanWrite=$scanClock.ElapsedMilliseconds
                        Write-SyncProgress -Id 3 -Activity 'Scanning files' -Status ('{0}: {1} file(s) read, {2}' -f
                            (Split-Path -Leaf $Root),$hashedFiles,(Format-TransferSize $hashedBytes))
                    }
                    if ($before.Length -ne $after.Length -or $before.LastWriteTimeUtc -ne $after.LastWriteTimeUtc -or
                        $after.Length -ne $length -or $after.LastWriteTimeUtc -ne $modified) {
                        throw "File changed while scanning: $($item.FullName)"
                    }
                    $files[$rel]=@{Hash=$hash; Length=$after.Length; Modified=$after.LastWriteTimeUtc.ToString('o')}
                }
            }
        }
    }
    @{Files=$files; Dirs=$dirs}
}
function Hash($Files,[string]$Key) { if ($Files.ContainsKey($Key)) { [string]$Files[$Key].Hash } else { $null } }
# Sorted union of key maps and key lists, without Sort-Object's per-element pipeline cost.
function UnionKeys([object[]]$Sources) {
    $unique=New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($source in $Sources) {
        if ($null -eq $source) { continue }
        if ($source -is [string]) { $null=$unique.Add($source); continue }
        if ($source -is [hashtable]) {
            foreach ($key in $source.Keys) { $null=$unique.Add([string]$key) }
        } else {
            foreach ($key in $source) { $null=$unique.Add([string]$key) }
        }
    }
    $keys=New-Object 'string[]' $unique.Count
    $unique.CopyTo($keys)
    [Array]::Sort($keys)
    $keys
}
function ReadState([string]$Root) {
    $p=Join-Path $Root 'backup_version.txt'
    if (-not (Test-Path -LiteralPath $p)) { return $null }
    $obj=Get-Content -LiteralPath $p -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($obj.Schema -ne 1 -and $obj.Schema -ne 2) { throw "Unsupported version file at $Root" }
    $files=@{}; $computers=@{}; $cache=@{}
    foreach ($prop in $obj.Files.PSObject.Properties) {
        $null=LocalPath $Root $prop.Name
        $files[$prop.Name]=@{Hash=[string]$prop.Value.Hash}
        # A complete record can skip hashing later; anything else is rehashed. Schema 1 has no sizes or times.
        $length=$prop.Value.PSObject.Properties['Length']; $modified=$prop.Value.PSObject.Properties['Modified']
        if ($null -ne $length -and $null -ne $modified) {
            $cache[$prop.Name]=@{Hash=[string]$prop.Value.Hash; Length=[long]$length.Value; Modified=[string]$modified.Value}
        }
    }
    foreach ($prop in $obj.Computers.PSObject.Properties) { $computers[$prop.Name]=[long]$prop.Value }
    @{PairId=[string]$obj.PairId; Generation=[long]$obj.Generation; Files=$files; Computers=$computers; Cache=$cache;
        RawHash=(Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash}
}
function AssertCurrent([string]$Path,$Expected) {
    if ($null -eq $Expected) {
        if (Test-Path -LiteralPath $Path) { throw "Path appeared after scan: $Path" }
    } else {
        if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "File disappeared: $Path" }
        if ((Get-ContentHash $Path ([IO.Path]::GetFileName($Path)) 'Checking') -ne $Expected) { throw "File changed after scan: $Path" }
    }
}
function Recover([string]$Root,[string]$Relative,[string]$Expected) {
    $from=LocalPath $Root $Relative
    $recovery=Join-Path (Join-Path $Root '.backup_sync_recovery') $script:RunId
    $to=LocalPath $recovery $Relative
    $null=New-Item -ItemType Directory -Path (Split-Path -Parent $to) -Force
    [IO.File]::Copy($from,$to,$false)
    if ((Get-FileHash -LiteralPath $to -Algorithm SHA256).Hash -ne $Expected) { throw "File changed after scan: $Relative" }
}
# Timestamp of a recovery run folder name ("yyyyMMdd-HHmmss-<guid>"), or $null when the name is not one.
function RunStamp([string]$Name) {
    if ($Name.Length -lt 15) { return $null }
    $stamp=[DateTime]::MinValue
    if ([DateTime]::TryParseExact($Name.Substring(0,15),'yyyyMMdd-HHmmss',[Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::None,[ref]$stamp)) { return $stamp }
    return $null
}
# How long recovery copies are kept, from "# Recovery: keep <n> runs" or "# Recovery: keep <n> days" in
# backup_setup.txt. A missing line means "keep everything", which is how it behaved before the setting
# existed, so an older configuration file keeps every run.
function ReadRecoveryRetention([string[]]$Lines) {
    foreach ($line in $Lines) {
        if ($line -notmatch '^\s*#\s*Recovery:\s*keep\s+(.+?)\s*$') { continue }
        $value=$Matches[1]
        if ($value -match '^(\d+)\s+runs?$') { return @{KeepRuns=[Math]::Max(1,[int]$Matches[1]); KeepDays=0} }
        if ($value -match '^(\d+)\s+days?$') { return @{KeepRuns=0; KeepDays=[Math]::Max(1,[int]$Matches[1])} }
        return @{KeepRuns=0; KeepDays=0}
    }
    @{KeepRuns=0; KeepDays=0}
}
# How many files are copied at once, from "# Workers: <n>" in backup_setup.txt. A missing line means one,
# which is what every configuration written before the setting existed gets, and what the engine did.
function ReadWorkerCount([string[]]$Lines) {
    foreach ($line in $Lines) {
        if ($line -notmatch '^\s*#\s*Workers:\s*(\d+)\s*$') { continue }
        return [Math]::Max(1,[Math]::Min(16,[int]$Matches[1]))
    }
    return 1
}
# Removes the recovery run folders the limit no longer covers and returns how many went. Only folders named
# like a run are considered, so anything else a user put in there survives; the run of this pass always does.
function PruneRecovery([string]$Root,[string]$CurrentRunId,[int]$KeepRuns,[int]$KeepDays) {
    if ($KeepRuns -le 0 -and $KeepDays -le 0) { return 0 }
    $recovery=Join-Path $Root '.backup_sync_recovery'
    if (-not (Test-Path -LiteralPath $recovery -PathType Container)) { return 0 }
    # Names sort like timestamps, so descending order is newest first.
    $sorted=@(Get-ChildItem -LiteralPath $recovery -Directory -Force -ErrorAction SilentlyContinue | Sort-Object -Property Name -Descending)
    $cutoff=[DateTime]::Now.AddDays(-$KeepDays)
    $removed=0; $kept=0
    foreach ($item in $sorted) {
        $stamp=RunStamp $item.Name
        if ($null -eq $stamp) { continue }
        if ($item.Name -eq $CurrentRunId) { $kept++; continue }
        if ($KeepRuns -gt 0) {
            if ($kept -lt $KeepRuns) { $kept++; continue }
        } elseif ($stamp -ge $cutoff) { continue }
        try { Remove-Item -LiteralPath $item.FullName -Recurse -Force -ErrorAction Stop; $removed++ }
        catch { Write-Host ("Recovery folder could not be removed: {0} ({1})" -f $item.FullName,$_.Exception.Message) }
    }
    return $removed
}
# Returns the hash both sides now hold, so the closing scan can record it instead of reading the file again.
# -Fresh is the first copy: there is no approved hash from a scan to compare against, so the bytes read out of
# the source are the reference and one pass both copies and hashes them. The read-back still proves the write
# landed. A source that changed during that single read leaves a torn copy, and the baseline written from the
# hash this returns is what catches it: the next sync compares it with the source and copies the file again.
function CopyChecked([string]$FromRoot,[string]$ToRoot,[string]$Relative,[string]$FromHash,$ToHash,[switch]$Fresh) {
    $from=LocalPath $FromRoot $Relative; $to=LocalPath $ToRoot $Relative
    # Cheap checks first: a file that vanished or a destination that appeared is a clear refusal, not a copy
    # that ends in a lock violation. Neither reads the file.
    if (-not (Test-Path -LiteralPath $from -PathType Leaf)) { throw "File disappeared: $from" }
    if ($null -eq $ToHash -and (Test-Path -LiteralPath $to)) { throw "Path appeared after scan: $to" }
    $null=New-Item -ItemType Directory -Path (Split-Path -Parent $to) -Force
    $temp=Join-Path (Split-Path -Parent $to) ('.backup-sync-tmp-'+[guid]::NewGuid().ToString('N'))
    try {
        # One read of the source does both jobs. The buffered copy hashes the bytes as they pass, so a source
        # that changed under us is caught by comparing what was copied with what the scan approved. Hashing
        # the source before and after the copy - what this used to do - read a large file four times over to
        # answer one question, which is what made a first sync crawl and thrash the disk.
        $copiedHash=CopyFileWithProgress $from $temp $Relative -AlwaysHash:$Fresh
        $expected=$FromHash
        if ($Fresh) {
            if ($null -eq $copiedHash) { throw "Could not hash while copying: $Relative" }
            $expected=$copiedHash
        } elseif ($null -ne $copiedHash -and $copiedHash -ne $FromHash) { throw "File changed while it was being copied: $Relative" }
        # The one read that stays: what was written is read back, because a bad write is not visible from
        # this side of the disk.
        if ((Get-ContentHash $temp $Relative 'Verifying') -ne $expected) { throw "Copy verification failed: $Relative" }
        if ($null -ne $ToHash) {
            Recover $ToRoot $Relative $ToHash
            [IO.File]::Replace($temp,$to,[System.Management.Automation.Language.NullString]::Value)
        } else { [IO.File]::Move($temp,$to) }
        if ($script:SyncCopyLog) { Write-Host "Copied $Relative -> $to" }
    } finally { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force } }
    $expected
}

# Copies the given files on a runspace pool and returns @{Hashes=<path, hash>}. Only the copies go wide:
# every item is an independent path, and CopyChecked already writes its data through a per-path temp file,
# so two workers can never touch the same destination. Everything that has to stay in order - the conflict
# questions, the deletions with their recovery copy, the progress bars, the baseline - stays on the run thread.
# A failure is rethrown after every worker has stopped, so no copy is still writing when the run gives up.
# -Fresh hands every item to CopyChecked -Fresh, which is what the first copy of a tree needs: the destination
# holds nothing to compare against, so the worker only asks whether a link or an older copy is in the way.
function CopyCheckedParallel {
    param([object[]]$Items,[int]$Workers,[string]$CommonScript,[string]$RunId,
        [hashtable]$Sizes=@{},[long]$TotalBytes=0,[int]$FileCount=0,[int]$BaseFiles=0,[long]$BaseBytes=0,
        [switch]$Fresh)
    $queue=[System.Collections.Concurrent.ConcurrentQueue[object]]::new()
    foreach ($item in $Items) { $queue.Enqueue($item) }
    $finished=[System.Collections.Concurrent.ConcurrentQueue[object]]::new()
    $worker={
        param($CommonScript,$Queue,$Finished,$RunId,[bool]$Fresh)
        . $CommonScript
        $script:RunId=$RunId
        # A worker draws no bars and writes no progress file: the run thread owns both, so two workers cannot
        # overwrite each other's numbers. Its "Copied" line is printed by the run thread from this record.
        $script:SyncProgressEnabled=$false
        $script:SyncProgressFile=''
        $script:SyncCopyLog=$false
        $item=$null
        while ($Queue.TryDequeue([ref]$item)) {
            $record=@{Path=$item.Relative; ToRoot=$item.ToRoot; Ok=$true; Hash=$null; Error=''}
            try {
                if ($Fresh) {
                    $existing=Get-Item -LiteralPath (LocalPath $item.ToRoot $item.Relative) -Force -ErrorAction SilentlyContinue
                    $toHash=$null
                    if ($null -ne $existing) {
                        if ($null -ne (LinkTargetOf $existing.FullName)) { Remove-Item -LiteralPath $existing.FullName -Force }
                        else { $toHash=(Get-ContentHash $existing.FullName $item.Relative 'Reading') }
                    }
                    $record.Hash=CopyChecked $item.FromRoot $item.ToRoot $item.Relative $null $toHash -Fresh
                } else {
                    $record.Hash=CopyChecked $item.FromRoot $item.ToRoot $item.Relative $item.FromHash $item.ToHash
                }
            } catch { $record.Ok=$false; $record.Error=$_.Exception.Message }
            $Finished.Enqueue($record)
            $item=$null
        }
    }
    # Results are collected as they arrive, not only after the join: the progress loop below already drains the
    # queue, so a second drain at the end would find it empty and every hash would be lost.
    $hashes=@{}; $failure=''
    $pool=[runspacefactory]::CreateRunspacePool(1,$Workers)
    $pool.Open()
    $jobs=New-Object 'Collections.Generic.List[object]'
    $doneFiles=$BaseFiles; $doneBytes=[long]$BaseBytes; $lastPath=''
    try {
        for ($index=0; $index -lt $Workers; $index++) {
            $shell=[powershell]::Create()
            $shell.RunspacePool=$pool
            $null=$shell.AddScript($worker).AddArgument($CommonScript).AddArgument($queue).AddArgument($finished).AddArgument($RunId).AddArgument([bool]$Fresh.IsPresent)
            $jobs.Add(@{Shell=$shell; Handle=$shell.BeginInvoke()})
        }
        while ($true) {
            $pending=0
            foreach ($job in $jobs) { if (-not $job.Handle.IsCompleted) { $pending++ } }
            $record=$null
            while ($finished.TryDequeue([ref]$record)) {
                $doneFiles++; $lastPath=$record.Path
                if ($Sizes.ContainsKey($record.Path)) { $doneBytes+=[long]$Sizes[$record.Path] }
                if ($record.Ok) {
                    $hashes[$record.Path]=$record.Hash
                    Write-Host ("Copied {0} -> {1}" -f $record.Path,(LocalPath $record.ToRoot $record.Path))
                } elseif (-not $failure) { $failure=$record.Error }
            }
            $percent=if ($TotalBytes -gt 0) { [int](100*$doneBytes/$TotalBytes) } else { [int](100*$doneFiles/[Math]::Max(1,$FileCount)) }
            $status='{0} of {1}: copying {2} at a time ({3} of {4})' -f $doneFiles,$FileCount,$Workers,(Format-TransferSize $doneBytes),(Format-TransferSize $TotalBytes)
            Write-SyncProgress -Id 1 -Status $status -Percent $percent -Bytes $doneBytes -TotalBytes $TotalBytes `
                -Files $doneFiles -FileCount $FileCount -Current $lastPath
            if ($pending -eq 0) { break }
            Start-Sleep -Milliseconds 200
        }
        foreach ($job in $jobs) {
            try { $null=$job.Shell.EndInvoke($job.Handle) }
            catch { Write-Host ("A copy worker stopped: {0}" -f $_.Exception.Message) }
            $job.Shell.Dispose()
        }
    } finally { $pool.Close(); $pool.Dispose() }
    $record=$null
    while ($finished.TryDequeue([ref]$record)) {
        if ($record.Ok) { $hashes[$record.Path]=$record.Hash }
        elseif (-not $failure) { $failure=$record.Error }
    }
    if ($failure) { throw $failure }
    @{Hashes=$hashes}
}
# Resolved target of a symbolic link/junction, or $null for an ordinary file.
function LinkTargetOf([string]$Path) {
    $item=Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if ($null -eq $item) { return $null }
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) { return $null }
    $target=$item.PSObject.Properties['LinkTarget']
    if ($null -ne $target -and $target.Value) { return [string]($target.Value | Select-Object -First 1) }
    $legacy=$item.PSObject.Properties['Target']
    if ($null -ne $legacy -and $legacy.Value) { return [string]($legacy.Value | Select-Object -First 1) }
    return $null
}
# Symbolic link first (works across volumes), then a fallback that needs no rights: a hard link for a
# file, a junction for a folder. A junction keeps a whole folder in one place without elevation.
function NewLink([string]$Target,[string]$LinkPath,[switch]$Container) {
    $parent=Split-Path -Parent $LinkPath
    if ($parent) { $null=New-Item -ItemType Directory -Path $parent -Force }
    $symbolicError=''
    try {
        $null=New-Item -ItemType SymbolicLink -Path $LinkPath -Target $Target -ErrorAction Stop
        return 'Symbolic'
    } catch { $symbolicError=$_.Exception.Message }
    if ($Container) {
        try {
            $null=New-Item -ItemType Junction -Path $LinkPath -Target $Target -ErrorAction Stop
            return 'Junction'
        } catch {
            throw ("Could not link the folder '$LinkPath' to '$Target'. A folder symbolic link needs administrator " +
                "rights or Developer Mode; a junction needs a local volume. Symbolic: $symbolicError Junction: $($_.Exception.Message)")
        }
    }
    try {
        $null=New-Item -ItemType HardLink -Path $LinkPath -Target $Target -ErrorAction Stop
        return 'Hard'
    } catch {
        throw ("Could not link '$LinkPath' to '$Target'. A file symbolic link needs administrator rights or Developer Mode; " +
            "a hard link needs both paths on the same volume. Symbolic: $symbolicError Hard: $($_.Exception.Message)")
    }
}
# Removes whatever sits where a link belongs. Duplicate bytes are dropped so the space comes back;
# anything the source does not carry identically is kept in the recovery folder first.
function ClearForLink([string]$SourceRoot,[string]$DestinationRoot,[string]$Relative) {
    $linkPath=LocalPath $DestinationRoot $Relative
    $existing=Get-Item -LiteralPath $linkPath -Force -ErrorAction SilentlyContinue
    if ($null -eq $existing) { return }
    if (($existing.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        # Remove the link itself: Remove-Item -Recurse on a folder link would follow it and empty the target.
        if ($existing.PSIsContainer) { [IO.Directory]::Delete($linkPath,$false) } else { [IO.File]::Delete($linkPath) }
        return
    }
    if (-not $existing.PSIsContainer) {
        Recover $DestinationRoot $Relative (Get-FileHash -LiteralPath $linkPath -Algorithm SHA256).Hash
        Remove-Item -LiteralPath $linkPath -Force
        return
    }
    $removed=0; $kept=0
    $items=@(Get-ChildItem -LiteralPath $linkPath -Recurse -Force -ErrorAction Stop)
    foreach ($item in $items) {
        if ($item.PSIsContainer) { continue }
        $sub=$item.FullName.Substring($DestinationRoot.Length+1).Replace('\','/')
        $sourceCopy=LocalPath $SourceRoot $sub
        $hash=(Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash
        if ((Test-Path -LiteralPath $sourceCopy -PathType Leaf) -and
            (Get-FileHash -LiteralPath $sourceCopy -Algorithm SHA256).Hash -eq $hash) {
            Remove-Item -LiteralPath $item.FullName -Force
            $removed++
            continue
        }
        Recover $DestinationRoot $sub $hash
        Remove-Item -LiteralPath $item.FullName -Force
        $kept++
    }
    Remove-Item -LiteralPath $linkPath -Recurse -Force
    if ($removed -gt 0 -or $kept -gt 0) {
        Write-Host ("Replaced the real folder '{0}': {1} duplicate file(s) removed, {2} other file(s) kept in .backup_sync_recovery." -f $Relative,$removed,$kept)
    }
}
function WriteState([string]$Root,[string]$Json) {
    $path=Join-Path $Root 'backup_version.txt'
    $temp=Join-Path $Root ('.backup-sync-tmp-'+[guid]::NewGuid().ToString('N'))
    try {
        [IO.File]::WriteAllText($temp,$Json,(New-Object Text.UTF8Encoding($false)))
        if (Test-Path -LiteralPath $path) {
            Recover $Root 'backup_version.txt' (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
            [IO.File]::Replace($temp,$path,[System.Management.Automation.Language.NullString]::Value)
        } else { [IO.File]::Move($temp,$path) }
    } finally { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force } }
}
# Parse the same rule format for normal sync and initialization.
function SetSelectionRules([string[]]$Lines,[int]$Start=0) {
    $script:Includes=@(); $script:Excludes=@(); $script:LinkRules=@()
    for ($i=$Start; $i -lt $Lines.Count; $i++) {
        $line=$Lines[$i].Trim()
        if ($line -eq '' -or $line.StartsWith('#')) { continue }
        if ($line -notmatch '^[+\-$].+') { throw "Invalid selection rule: $line" }
        $pattern=$line.Substring(1).Trim().Replace('\','/').TrimEnd('/')
        if ([string]::IsNullOrWhiteSpace($pattern) -or $pattern.StartsWith('/') -or $pattern -match '^[A-Za-z]:' -or ($pattern -split '/') -contains '..') {
            throw "Rules must be relative paths without a drive letter or '..': $line"
        }
        if ($line[0] -eq '+') { $script:Includes+=$pattern }
        elseif ($line[0] -eq '-') { $script:Excludes+=$pattern }
        else { $script:LinkRules+=$pattern }
    }
}

function InitializeSource([string]$Source,[string]$Destination) {
    $init=Join-Path $Destination 'backup_init.txt'
    $version=Join-Path $Source 'backup_version.txt'
    if ((Test-Path -LiteralPath $version) -or -not (Test-Path -LiteralPath $init -PathType Leaf)) { return }
    Write-Host "`nDestination initialization rules found: $init"
    if ((Ask "Initialize source '$Source' by copying matching files from '$Destination'?" @('Y','N')) -eq 'N') {
        Write-Host 'Initialization skipped; continuing setup.'
        return
    }
    $initLocks=New-Object 'Collections.Generic.List[IDisposable]'
    $script:RunId=(Get-Date -Format 'yyyyMMdd-HHmmss')+'-init-'+[guid]::NewGuid().ToString('N').Substring(0,8)
    try {
        foreach ($root in @($Source,$Destination) | Sort-Object) {
            if (((Get-Item -LiteralPath $root -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Initialization roots cannot be links/junctions.' }
            $initLocks.Add([IO.File]::Open((Join-Path $root '.backup_sync.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None))
        }
        if (Test-Path -LiteralPath $version) { throw 'Source version file appeared during review; rerun setup.' }
        $initHash=(Get-FileHash -LiteralPath $init -Algorithm SHA256).Hash
        SetSelectionRules @(Get-Content -LiteralPath $init -Encoding UTF8)
        $from=Snapshot $Destination; $to=Snapshot $Source
        $plan=New-Object 'Collections.Generic.List[object]'
        foreach ($key in @($from.Files.Keys | Sort-Object)) {
            $fromHash=Hash $from.Files $key; $toHash=Hash $to.Files $key
            if ($fromHash -eq $toHash) { continue }
            if ($null -ne $toHash) {
                Write-Host "`nINITIALIZATION CONFLICT: $key" -ForegroundColor Yellow
                $choice=Ask 'Use (D)estination, keep (S)ource, or (A)bort setup' @('D','S','A')
                if ($choice -eq 'A') { throw 'Initialization cancelled before any files were copied.' }
                if ($choice -eq 'S') { continue }
            }
            $plan.Add(@{Path=$key; FromHash=$fromHash; ToHash=$toHash})
        }
        # Check both complete selected views again after interactive review.
        $checkFrom=Snapshot $Destination $from.Files; $checkTo=Snapshot $Source $to.Files
        foreach ($side in @(@{Old=$from.Files; New=$checkFrom.Files},@{Old=$to.Files; New=$checkTo.Files})) {
            if ($side.Old.Count -ne $side.New.Count) { throw 'Files changed during initialization review. Rerun setup.' }
            foreach ($key in $side.Old.Keys) {
                if ((Hash $side.Old $key) -ne (Hash $side.New $key)) { throw "File changed during initialization review: $key" }
            }
        }
        AssertCurrent $init $initHash
        if (Test-Path -LiteralPath $version) { throw 'Source version file appeared during review; rerun setup.' }
        foreach ($op in $plan) { CopyChecked $Destination $Source $op.Path $op.FromHash $op.ToHash }
        foreach ($key in @($from.Dirs.Keys | Sort-Object)) {
            $null=New-Item -ItemType Directory -Path (LocalPath $Source $key) -Force
        }
        Write-Host "Initialization complete: $($plan.Count) file(s) copied from destination to source."
        Write-Host 'No files were deleted. The normal sync will establish its own version baseline.'
    } finally { foreach ($handle in $initLocks) { $handle.Dispose() } }
}