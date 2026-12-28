$ErrorActionPreference = 'Stop'
$tool = Join-Path (Split-Path -Parent $PSScriptRoot) 'daemon\resolve-dev-save.ps1'
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('dev-recovery-' + [guid]::NewGuid().ToString('N'))
$checkout = Join-Path $fixture 'checkout'
$original = $env:LOCALAPPDATA
function Digest([string]$value) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($value)))).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
}
function Get-FixtureHash([string]$path) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { ([BitConverter]::ToString($sha.ComputeHash([IO.File]::ReadAllBytes($path)))).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
}
function Save-JsonFixture($path,$data) {
    [IO.File]::WriteAllText($path,($data | ConvertTo-Json -Depth 10 -Compress))
}
function Reject-Recovery([string]$pattern,[string]$approval='') {
    $errorText = ''
    try { & $tool -Checkout $checkout -Approval $approval -Reason 'Fixture review' | Out-Null }
    catch { $errorText = $_.Exception.Message }
    if ($errorText -notmatch $pattern) { throw "Expected $pattern, got $errorText" }
    if (!(Test-Path $pending) -or !(Test-Path $lease)) { throw 'Refusal lost evidence.' }
}
try {
    $env:LOCALAPPDATA = Join-Path $fixture 'state'
    $solution = Join-Path $checkout 'NexPlcLibraries.sln'
    $project = 'NexPlcLibraries.tsproj'
    $plc = 'NexPlcLibraries\NexPlcLibraries.plcproj'
    $root = Join-Path $env:LOCALAPPDATA 'NexPlcXaeMcp'
    $policy = Digest 'fixture-policy'
    $dir = Join-Path $root ('save-audits\' + (Digest $checkout.ToUpperInvariant()) + '\sessions\' + $policy)
    New-Item -ItemType Directory -Path $dir,(Join-Path $checkout 'NexPlcLibraries') | Out-Null
    foreach ($file in @('NexPlcLibraries.sln',$project,$plc)) { [IO.File]::WriteAllText((Join-Path $checkout $file),'fixture') }
    git -C $checkout init -q -b fix/fixture
    git -C $checkout add .
    git -C $checkout -c user.name=Fixture -c user.email=fixture@invalid -c core.hooksPath=NUL commit -q -m fixture
    if ($LASTEXITCODE) { throw 'Fixture Git setup failed.' }
    $lease = Join-Path $root ((Digest $solution.ToUpperInvariant()) + '.lease')
    $owner = @('2147483647', [DateTime]::UtcNow.AddMinutes(-1).Ticks.ToString(), (Get-Process -Id $PID).SessionId.ToString(),
        [Security.Principal.WindowsIdentity]::GetCurrent().User.Value,'nexplc-p4-dev-fixture',$solution,'owned')
    [IO.File]::WriteAllLines($lease,[string[]]$owner)
    $pending = Join-Path $dir 'pending.json'
    $archive = Join-Path $dir '20260101T000000003-11111111111111111111111111111111.json'
    $prior = Join-Path $dir '20260101T000000001-22222222222222222222222222222222.json'
    $base = Join-Path $dir 'baseline.json.pre-build-33333333333333333333333333333333'
    $before = @{'NexPlcLibraries.sln'= (Digest 'fixture'); $project=(Digest 'before'); $plc=(Digest 'before')}
    $after = $before.Clone()
    $after[$project] = Digest 'fixture'
    $after[$plc] = Digest 'fixture'
    Save-JsonFixture $prior @{solution=$solution;operation='File.SaveAll';state='completed_and_audited';saved=$true;safe=$true;afterHashes=$before}
    $build = Join-Path $dir '20260101T000000002-44444444444444444444444444444444.json'
    $buildRecord = @{solution=$solution;operation='offline_build';state='completed_and_audited';saved=$false;safe=$true;beforeHashes=$before;afterHashes=$before}
    Save-JsonFixture $build $buildRecord
    Save-JsonFixture $base @{solution=$solution;policyHash=$policy;gitHead=(git -C $checkout rev-parse HEAD);archive=$prior;archiveHash=(Get-FixtureHash $prior).ToLowerInvariant()}
    $record = @{solution=$solution;journal=$pending;operation='File.SaveAll';state='blocked';safe=$false;saved=$true
        beforeHashes=$before;afterHashes=$after;changes=@(
        @{file=$project;category='critical_project_metadata';beforeHash=$before[$project];afterHash=$after[$project]},
        @{file=$plc;category='critical_plc_project_metadata';beforeHash=$before[$plc];afterHash=$after[$plc]})}
    Save-JsonFixture $pending $record
    Save-JsonFixture $archive $record
    $preview = & $tool -Checkout $checkout
    if ($preview.review -cnotmatch '^[a-f0-9]{64}$') { throw 'Missing digest.' }
    $hash = $preview.review
    Reject-Recovery 'approval' ('0'*64)
    foreach ($key in @('state','operation','saved','safe','solution','journal')) {
        $bad = $record.Clone()
        $bad[$key] = 'unknown'
        Save-JsonFixture $pending $bad
        Save-JsonFixture $archive $bad
        Reject-Recovery 'terminal'
    }
    Save-JsonFixture $pending $record
    Reject-Recovery 'archive'
    Save-JsonFixture $archive $record
    $foreign = Join-Path $dir 'other'
    New-Item -ItemType Directory -Path $foreign | Out-Null
    [IO.File]::WriteAllText((Join-Path $foreign 'pending.json'),'unknown')
    Reject-Recovery 'one pending'
    [IO.File]::Move((Join-Path $foreign 'pending.json'),(Join-Path $fixture 'synthetic-other'))
    $active = $owner.Clone()
    $active[0] = [string]$PID
    [IO.File]::WriteAllLines($lease,[string[]]$active)
    Reject-Recovery 'process'
    [IO.File]::WriteAllLines($lease,[string[]]$owner)
    [IO.File]::SetLastWriteTimeUtc($lease,[IO.File]::GetLastWriteTimeUtc($pending).AddSeconds(5))
    Reject-Recovery 'Lease time'
    Save-JsonFixture $pending $record
    [IO.File]::SetLastWriteTimeUtc($lease,[IO.File]::GetLastWriteTimeUtc($pending).AddSeconds(-1))
    $buildRecord.safe = $false
    Save-JsonFixture $build $buildRecord
    Reject-Recovery 'Offline build'
    $buildRecord.safe = $true
    Save-JsonFixture $build $buildRecord
    $priorBytes = [IO.File]::ReadAllBytes($prior)
    [IO.File]::WriteAllText($prior,'damaged')
    Reject-Recovery 'policy/archive'
    [IO.File]::WriteAllBytes($prior,$priorBytes)
    $baseBytes = [IO.File]::ReadAllBytes($base)
    $badBase = [IO.File]::ReadAllText($base) | ConvertFrom-Json
    $badBase.policyHash = '0'*64
    Save-JsonFixture $base $badBase
    Reject-Recovery 'policy/archive'
    [IO.File]::WriteAllBytes($base,$baseBytes)
    $record.changes[0].category = 'unknown'
    Save-JsonFixture $pending $record
    Save-JsonFixture $archive $record
    Reject-Recovery 'Unsupported change'
    $record.changes[0].category = 'critical_project_metadata'
    Save-JsonFixture $pending $record
    Save-JsonFixture $archive $record
    [IO.File]::WriteAllText((Join-Path $checkout $project),'changed')
    Reject-Recovery 'approval' $hash
    $hash = (& $tool -Checkout $checkout).review
    $lh = (Get-FixtureHash $lease)
    $jh = (Get-FixtureHash $pending)
    $result = & $tool -Checkout $checkout -Approval $hash -Reason 'Fixture review'
    if ((Test-Path $pending) -or (Test-Path $lease) -or (Get-FixtureHash $result.journalArchive) -ne $jh -or
        (Get-FixtureHash $result.leaseArchive) -ne $lh -or (Get-FixtureHash $archive) -ne $jh -or
        (Get-Content $result.receipt -Raw | ConvertFrom-Json).disposition -ne 'abandoned_unsafe_save' -or
        (Test-Path (Join-Path $dir 'baseline.json')) -or [IO.File]::ReadAllText((Join-Path $checkout $project)) -ne 'changed') {throw 'Evidence/checkout invariant failed.'}
    $replay = $false
    try { & $tool -Checkout $checkout -Approval $hash -Reason 'Replay' | Out-Null } catch { $replay = $true }
    if (!$replay) {throw 'Replay accepted.'}
    Write-Output 'Dev disposition checks passed (offline synthetic records only).'
} finally {
    $env:LOCALAPPDATA = $original
    if ((Test-Path $fixture) -and (Resolve-Path $fixture).Path -eq $fixture -and (Split-Path $fixture -Leaf) -match '^dev-recovery-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $fixture -Force -Recurse
    }
}
