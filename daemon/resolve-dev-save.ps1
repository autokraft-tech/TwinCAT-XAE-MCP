# Operator-only disposition of a terminal, archived Dev SaveAll rejection.
# Never attach to XAE, accept an unsafe baseline, or change the checkout.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$Checkout,
    [string]$Approval,
    [switch]$InspectCreation,
    [switch]$AbandonCreation,
    [string]$Reason
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'git-checkout.ps1')

function Get-ReviewHash([string]$text) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text)))).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
}
function Get-FileDigest([string]$path) {
    $inputStream = [IO.File]::OpenRead($path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { ([BitConverter]::ToString($sha.ComputeHash($inputStream))).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose(); $inputStream.Dispose() }
}
function Assert-PlainPath([string]$path) {
    while ($path) {
        if ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) { throw "Linked path: $path" }
        $path = [IO.Path]::GetDirectoryName($path)
    }
}
function Get-PlainFiles([string]$directory) {
    foreach ($item in Get-ChildItem -LiteralPath $directory -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked entry: $($item.Name)" }
        if (!$item.PSIsContainer) { $item }
        elseif ($item.Name -ne '.git' -or $directory -ne $Checkout) { Get-PlainFiles $item.FullName }
    }
}
function Assert-Offline {
    # A forgotten daemon can still own a worker even if the XAE PID is gone.
    if ([Diagnostics.Process]::GetProcesses() | Where-Object { $_.ProcessName -in @('TcXaeShell','TcXaeShell64','devenv','Te1000Daemon') }) {
        throw 'Close all XAE and daemon processes normally before disposition.'
    }
}
function Get-CreationReview {
    $git = Get-XaeGitIdentity $Checkout
    if ($git.common -ne (Join-Path $Checkout '.git') -or $git.branch -cnotmatch '^(feature|fix)/.+$') {
        throw 'Primary feature or fix checkout required.'
    }
    Assert-PlainPath $lease
    Assert-PlainPath $history
    $fields = [IO.File]::ReadAllLines($lease)
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    if ($fields.Count -ne 7 -or $fields[6] -cne 'owned' -or $fields[5] -cne $solution -or
        $fields[4] -cnotmatch '^nexplc-p4-dev-[A-Za-z0-9_-]+$' -or $fields[3] -ne $sid -or
        $session -eq 0 -or $fields[2] -ne [string]$session -or [int]$fields[0] -le 0 -or
        [long]$fields[1] -le 0) { throw 'Invalid creation lease.' }
    $owners = @([Diagnostics.Process]::GetProcesses() | Where-Object { $_.Id -eq [int]$fields[0] })
    if ($InspectCreation) {
        if ($owners.Count -ne 1 -or $owners[0].StartTime.ToUniversalTime().Ticks -ne [long]$fields[1] -or
            $owners[0].SessionId -ne $session -or $owners[0].ProcessName -notin @('TcXaeShell','TcXaeShell64','devenv')) {
            throw 'Live lease mismatch.'
        }
    } elseif ($owners.Count) { throw 'Lease process still present.' }
    $pendingFiles = @(Get-PlainFiles $history | Where-Object Name -eq 'pending.json')
    if ($pendingFiles.Count -ne 1) { throw 'One pending journal required.' }
    $file = $pendingFiles[0]
    $policy = $file.Directory.Name
    if ($file.Directory.Parent.FullName -ne (Join-Path $history 'sessions') -or $policy -cnotmatch '^[0-9a-f]{64}$' -or
        [long]$fields[1] -gt $file.LastWriteTimeUtc.Ticks -or [IO.File]::GetLastWriteTimeUtc($lease) -gt $file.LastWriteTimeUtc) {
        throw 'Creation journal provenance mismatch.'
    }
    $hash = Get-FileDigest $file.FullName
    $report = [IO.File]::ReadAllText($file.FullName) | ConvertFrom-Json
    $tree = 'TIPC^NexPlc_Core^NexPlc_Core' + [char]0x9879 + [char]0x76ee
    $owner = @($fields[0],$fields[1],$fields[2],'NexPlcLibraries',$git.branch,$git.head,$policy) -join '|'
    $core = 'NexPlc_Core\NexPlc_Core.plcproj'
    $manager = 'NexPlcLibraries.tsproj'
    if ($report.state -cne 'blocked' -or $report.operation -cne 'File.SaveAll' -or
        $report.reason -cne 'Save outcome requires inspection: Unrelated System Manager change.' -or
        $report.psobject.Properties['saved'] -or $report.psobject.Properties['safe'] -or
        $report.solution -cne $solution -or $report.journal -cne $file.FullName -or
        $report.gitHead.Trim() -cne $git.head -or $report.gitStatusBefore -cne '' -or
        $report.policyHash -cne $policy -or $report.session -cne $owner -or
        $report.tree -cne $tree -or $report.rootId -cne 'NexPlc_Core' -or $report.project -cne $core.Replace('\','/') -or
        $report.template -cne 'Empty PLC Template' -or $report.previewHash -cnotmatch '^[a-f0-9]{64}$' -or
        ($report.expectedFiles -join '|') -cne "$manager|$core" -or [guid]$report.projectGuid -eq [guid]::Empty) {
        throw 'Not the historical Core creation failure.'
    }
    $status = @(git -C $Checkout status --porcelain=v1 --untracked-files=all)
    if ($LASTEXITCODE -ne 0 -or ($status -join '|') -cne ' M NexPlcLibraries.sln| M NexPlcLibraries.tsproj|?? NexPlc_Core/NexPlc_Core.plcproj') {
        throw 'Unexpected creation worktree.'
    }
    $tracked = @(git -C $Checkout -c core.quotepath=false ls-files)
    if ($LASTEXITCODE -ne 0 -or $tracked.Count -ne @($report.beforeHashes.psobject.Properties).Count -or
        ($tracked.Count + 1) -ne @($report.afterHashes.psobject.Properties).Count) { throw 'Incomplete creation inventory.' }
    $snapshot = [ordered]@{}
    foreach ($path in ($tracked + $core)) {
        $name = $path.Replace('/','\')
        $full = Join-Path $Checkout $name
        Assert-PlainPath $full
        $current = Get-FileDigest $full
        $snapshot[$name] = $current
        if ($report.afterHashes.$name -cnotmatch '^[0-9a-f]{64}$') { throw 'Missing pre-save hash.' }
        if ($name -ceq $core) { continue }
        $old = $report.beforeHashes.$name
        if ($old -cnotmatch '^[0-9a-f]{64}$' -or $old -cne $report.afterHashes.$name -or
            (($old -cne $current) -ne ($name -cin @('NexPlcLibraries.sln',$manager)))) { throw "Unexpected drift: $name" }
    }
    foreach ($name in @($manager,$core)) {
        $reader = [Xml.XmlReader]::Create((Join-Path $Checkout $name))
        try { $doc = New-Object Xml.XmlDocument; $doc.XmlResolver = $null; $doc.Load($reader) } finally { $reader.Dispose() }
        if ($name -ceq $manager) {
            $entries = $doc.SelectNodes('/TcSmProject/Project/Plc/Project')
            if ($entries.Count -ne 2 -or $entries[0].GetAttribute('Name') -cne 'NexPlcLibraries' -or
                $entries[1].GetAttribute('Name') -cne 'NexPlc_Core' -or $entries[1].GetAttribute('PrjFilePath') -cne $core -or
                [guid]$entries[1].GetAttribute('GUID') -ne [guid]$report.projectGuid -or
                [guid]$entries[0].GetAttribute('GUID') -eq [guid]$report.projectGuid) { throw 'Manager identity mismatch.' }
        } else {
            $ids = $doc.SelectNodes("/*[local-name()='Project']/*[local-name()='PropertyGroup']/*[local-name()='ProjectGuid']")
            $names = $doc.SelectNodes("/*[local-name()='Project']/*[local-name()='PropertyGroup']/*[local-name()='Name']")
            if ($ids.Count -ne 1 -or [guid]$ids[0].InnerText -ne [guid]$report.projectGuid -or $names.Count -ne 1 -or
                $names[0].InnerText -cne 'NexPlc_Core' -or $doc.SelectSingleNode("//*[local-name()='Compile']")) { throw 'Core identity mismatch.' }
        }
    }
    if ((Get-FileDigest $file.FullName) -cne $hash) { throw 'Journal changed during inspection.' }
    [ordered]@{version=1; disposition='abandoned_core_creation'; solution=$solution; policy=$policy; user=$sid
        session=$session; pipe=$fields[4]; oldPid=$fields[0]; startTicks=$fields[1]; lease=$lease; leaseHash=(Get-FileDigest $lease)
        journal=$file.FullName; journalHash=$hash; branch=$git.branch; head=$git.head; projectGuid=$report.projectGuid; currentFiles=$snapshot}
}

function Get-DevReview {
    Assert-Offline
    if ($AbandonCreation) { return Get-CreationReview }
    $git = Get-XaeGitIdentity $Checkout
    if ($git.common -ne (Join-Path $Checkout '.git')) { throw 'Only the fixed primary checkout is supported.' }
    Assert-PlainPath $lease
    Assert-PlainPath $history
    $fields = [IO.File]::ReadAllLines($lease)
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    if ($fields.Count -ne 7 -or $fields[6] -cne 'owned' -or $fields[5] -ne $solution -or
        $fields[4] -cnotmatch '^nexplc-p4-dev-[A-Za-z0-9_-]+$' -or $fields[3] -ne $sid -or
        $session -eq 0 -or $fields[2] -ne [string]$session -or [int]$fields[0] -le 0 -or
        [long]$fields[1] -le 0 -or [long]$fields[1] -gt [DateTime]::UtcNow.Ticks) { throw 'Invalid owned Dev lease.' }
    if ([Diagnostics.Process]::GetProcesses() | Where-Object { $_.Id -eq [int]$fields[0] }) { throw 'Lease process still present.' }
    $all = @(Get-PlainFiles $history)
    $pending = @($all | Where-Object Name -eq 'pending.json')
    if ($pending.Count -ne 1) { throw 'Require exactly one pending journal in this checkout history.' }
    $file = $pending[0]
    $dir = $file.Directory
    if ($dir.Parent.FullName -ne (Join-Path $history 'sessions') -or $dir.Name -cnotmatch '^[0-9a-f]{64}$' -or
        [long]$fields[1] -gt $file.LastWriteTimeUtc.Ticks -or [IO.File]::GetLastWriteTimeUtc($lease) -gt $file.LastWriteTimeUtc) {
        throw 'Lease time or session policy mismatch.'
    }
    $report = [IO.File]::ReadAllText($file.FullName) | ConvertFrom-Json
    if ($report.state -cne 'blocked' -or $report.operation -cne 'File.SaveAll' -or
        $report.saved -isnot [bool] -or !$report.saved -or $report.safe -isnot [bool] -or $report.safe -or
        $report.solution -ne $solution -or $report.journal -ne $file.FullName) { throw 'Not a terminal rejected SaveAll for this solution.' }
    $hash = Get-FileDigest $file.FullName
    $siblings = @($all | Where-Object DirectoryName -eq $dir.FullName)
    $archives = @($siblings | Where-Object { $_.Name -cmatch '^\d{8}T\d{9}-[a-f0-9]{32}\.json$' })
    $copy = @($archives | Where-Object { (Get-FileDigest $_.FullName) -ceq $hash })
    if ($copy.Count -ne 1) { throw 'Missing or ambiguous byte-identical failure archive.' }
    if (Test-Path -LiteralPath (Join-Path $dir.FullName 'baseline.json')) { throw 'Active baseline present.' }
    $baselines = @($siblings | Where-Object { $_.Name -cmatch '^baseline\.json\.pre-build-[a-f0-9]{32}$' })
    $matchesBefore = @()
    foreach ($candidate in $baselines) {
        $base = [IO.File]::ReadAllText($candidate.FullName) | ConvertFrom-Json
        if ($base.policyHash -cne $dir.Name -or $base.solution -ne $solution -or $base.archive -notin $archives.FullName -or
            $base.archiveHash -cne (Get-FileDigest $base.archive)) { throw 'Pre-build policy/archive mismatch.' }
        $prior = [IO.File]::ReadAllText($base.archive) | ConvertFrom-Json
        if ($prior.state -cne 'completed_and_audited' -or $prior.solution -ne $solution -or $prior.operation -cne 'File.SaveAll' -or
            $prior.saved -isnot [bool] -or !$prior.saved -or $prior.safe -isnot [bool] -or !$prior.safe) { throw 'Invalid pre-build audit.' }
        if (($prior.afterHashes | ConvertTo-Json -Compress) -ceq ($report.beforeHashes | ConvertTo-Json -Compress)) {
            $matchesBefore += $candidate
            $originalHead = $base.gitHead.Trim()
        }
    }
    if ($matchesBefore.Count -ne 1 -or $originalHead -cnotmatch '^[0-9a-f]{40}$') { throw 'Missing or ambiguous pre-build snapshot.' }
    git -C $Checkout merge-base --is-ancestor $originalHead $git.head
    if ($LASTEXITCODE) { throw 'Original commit is not an ancestor.' }
    $allowed = @{'NexPlcLibraries.tsproj'='critical_project_metadata'; 'NexPlcLibraries\NexPlcLibraries.plcproj'='critical_plc_project_metadata'}
    # A reviewed abandonment is limited to the first post-build metadata save.
    $ordered = @($archives | Sort-Object Name)
    if ($ordered.Count -lt 3 -or $ordered[-1].FullName -ne $copy[0].FullName -or
        $ordered[-3].FullName -ne ([IO.File]::ReadAllText($matchesBefore[0].FullName) | ConvertFrom-Json).archive) {
        throw 'Incomplete save/build/failure archive chain.'
    }
    $build = [IO.File]::ReadAllText($ordered[-2].FullName) | ConvertFrom-Json
    $expected = $report.beforeHashes | ConvertTo-Json -Compress
    if ($build.solution -ne $solution -or $build.operation -cne 'offline_build' -or $build.state -cne 'completed_and_audited' -or
        $build.safe -isnot [bool] -or !$build.safe -or $build.saved -isnot [bool] -or $build.saved -or
        ($build.beforeHashes | ConvertTo-Json -Compress) -cne $expected -or ($build.afterHashes | ConvertTo-Json -Compress) -cne $expected) {
        throw 'Offline build evidence mismatch.'
    }
    $changed = @()
    foreach ($change in $report.changes) {
        $name = $change.file
        if (!$allowed.ContainsKey($name) -or $name -in $changed -or $change.category -cne $allowed[$name] -or
            $change.beforeHash -cne $report.beforeHashes.$name -or $change.afterHash -cne $report.afterHashes.$name -or
            $change.beforeHash -ceq $change.afterHash) { throw 'Unsupported change or hash mismatch.' }
        $changed += $name
    }
    if (!$changed.Count -or !$report.beforeHashes.'NexPlcLibraries.sln' -or
        @($report.beforeHashes.psobject.Properties).Count -ne @($report.afterHashes.psobject.Properties).Count) {
        throw 'Incomplete snapshot.'
    }
    $snapshot = [ordered]@{}
    foreach ($entry in Get-PlainFiles $Checkout | Sort-Object FullName) {
        $snapshot[$entry.FullName.Substring($Checkout.Length+1)] = Get-FileDigest $entry.FullName
    }
    $drift = @()
    foreach ($entry in $report.beforeHashes.psobject.Properties) {
        $name = $entry.Name
        $after = $report.afterHashes.$name
        if ($after -cnotmatch '^[a-f0-9]{64}$' -or $entry.Value -cnotmatch '^[a-f0-9]{64}$' -or
            ($entry.Value -cne $after -and $name -notin $changed)) { throw 'Unaccounted audit delta.' }
        if ($snapshot[$name] -cne $after) { $drift += $name }
    }
    if ($snapshot['NexPlcLibraries.sln'] -cne $report.afterHashes.'NexPlcLibraries.sln') { throw 'Solution content changed.' }
    $status = @(git -C $Checkout status --porcelain=v1 --untracked-files=all)
    if ($LASTEXITCODE -or @($status | Where-Object {$_ -cnotmatch '^ M '}).Count) { throw 'Unexpected Git index or untracked files.' }
    [ordered]@{
        version=1; disposition='abandoned_unsafe_save'; solution=$solution; policy=$dir.Name
        user=$sid; session=$session; pipe=$fields[4]; oldPid=$fields[0]; startTicks=$fields[1]
        lease=$lease; leaseHash=(Get-FileDigest $lease); journal=$file.FullName; journalHash=$hash
        failureArchive=$copy[0].FullName; preBuild=$matchesBefore[0].FullName; preBuildHash=(Get-FileDigest $matchesBefore[0].FullName)
        buildArchive=$ordered[-2].FullName; buildHash=(Get-FileDigest $ordered[-2].FullName)
        originalHead=$originalHead; branch=$git.branch; head=$git.head; status=$status; blockedChanges=$changed
        changedSinceFailure=$drift; currentFiles=$snapshot
    }
}

$Checkout = (Resolve-Path -LiteralPath $Checkout).Path
$solution = Join-Path $Checkout 'NexPlcLibraries.sln'
Assert-PlainPath $solution
if (Test-Path -LiteralPath (Join-Path $Checkout 'MySPT_Machine\MySPT_Machine.sln')) { throw 'Ambiguous solution layout.' }
$root = Join-Path $env:LOCALAPPDATA 'NexPlcXaeMcp'
$key = (Get-ReviewHash $solution.ToUpperInvariant()).ToUpperInvariant()
$history = Join-Path $root ('save-audits\' + (Get-ReviewHash $Checkout.ToUpperInvariant()))
$lease = Join-Path $root ($key + '.lease')
if ($InspectCreation) {
    if ($Approval -or $AbandonCreation -or $Reason) { throw 'Inspection is read-only.' }
    $inspection = Get-CreationReview
    $inspection.disposition = 'blocked_inspection_only'
    return [pscustomobject]$inspection
}
$mutex = [Threading.Mutex]::new($false,('Global\NexPlcXae_' + $key))
$held = $false
try {
    $held = $mutex.WaitOne(0)
    if (!$held) { throw 'Another owner holds the solution mutex.' }
    $evidence = Get-DevReview
    $digest = Get-ReviewHash ($evidence | ConvertTo-Json -Depth 8 -Compress)
    if (!$Approval) {
        return [pscustomobject]@{review=$digest; evidence=[pscustomobject]$evidence}
    }
    if ($Approval -cne $digest -or [string]::IsNullOrWhiteSpace($Reason)) { throw 'Explicit review approval and reason required.' }
    $pending = $evidence.journal
    $receipt = Join-Path (Split-Path -LiteralPath $pending) ('abandoned-' + $digest + '.json')
    $leaseArchive = $lease + '.lost-' + $evidence.leaseHash
    $journalArchive = $pending + '.blocked-' + $evidence.journalHash
    if ((Test-Path -LiteralPath $leaseArchive) -or (Test-Path -LiteralPath $journalArchive)) { throw 'Prior evidence already exists.' }
    $decision = [ordered]@{disposition=$evidence.disposition; review=$digest; reason=$Reason; utc=[DateTime]::UtcNow.ToString('o')
        journalArchive=$journalArchive; leaseArchive=$leaseArchive; evidence=$evidence}
    $bytes = [Text.Encoding]::UTF8.GetBytes(($decision | ConvertTo-Json -Depth 10 -Compress))
    $stream = [IO.File]::Open($receipt,'CreateNew','Write','None')
    try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
    if ((Get-ReviewHash ((Get-DevReview) | ConvertTo-Json -Depth 8 -Compress)) -cne $digest) {
        throw 'Evidence changed during disposition. Preserve the receipt and diagnose.'
    }
    # Hold the same mutex as createOnce. Keep pending as the last barrier.
    if ((Get-FileDigest $receipt) -cne (Get-ReviewHash ([Text.Encoding]::UTF8.GetString($bytes)))) { throw 'Receipt verification failed.' }
    [IO.File]::Move($lease,$leaseArchive)
    if ((Get-FileDigest $leaseArchive) -cne $evidence.leaseHash -or (Get-FileDigest $pending) -cne $evidence.journalHash) {
        throw 'Evidence changed. Preserve pending and diagnose.'
    }
    Assert-Offline
    [IO.File]::Move($pending,$journalArchive)
    if ((Get-FileDigest $journalArchive) -cne $evidence.journalHash) { throw 'Journal archive verification failed.' }
    [pscustomobject]@{receipt=$receipt; leaseArchive=$leaseArchive; journalArchive=$journalArchive}
} finally {
    if ($held) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
