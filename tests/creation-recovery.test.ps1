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
    $head = git -C $checkout rev-parse HEAD
    $core = 'NexPlc_Core\NexPlc_Core.plcproj'
    $id = [guid]::NewGuid().ToString()
    $baseline = @{'NexPlcLibraries.sln'=(Digest 'fixture'); $project=(Digest 'fixture'); $plc=(Digest 'fixture')}
    $preSave = $baseline.Clone()
    $preSave[$core] = Digest 'pre-save'
    $record = @{solution=$solution; state='blocked'; operation='File.SaveAll'; rootId='NexPlc_Core'; projectGuid=$id
        policyHash=$policy; gitHead=$head; gitStatusBefore=''; journal=$pending; beforeHashes=$baseline; afterHashes=$preSave
        session=(@($owner[0],$owner[1],$owner[2],'NexPlcLibraries','fix/fixture',$head,$policy) -join '|')
        reason='Save outcome requires inspection: Unrelated System Manager change.'; previewHash=(Digest 'ticket')
        tree=('TIPC^NexPlc_Core^NexPlc_Core' + [char]0x9879 + [char]0x76ee)
        template='Empty PLC Template'; project=$core.Replace('\','/'); expectedFiles=@($project,$core)}
    New-Item -ItemType Directory -Path (Join-Path $checkout 'NexPlc_Core') | Out-Null
    [IO.File]::WriteAllText($solution,'changed')
    [IO.File]::WriteAllText((Join-Path $checkout $project),"<TcSmProject><Project><Plc><Project Name='NexPlcLibraries' GUID='$([guid]::NewGuid())'/><Project Name='NexPlc_Core' GUID='$id' PrjFilePath='$core'/></Plc></Project></TcSmProject>")
    [IO.File]::WriteAllText((Join-Path $checkout $core),"<Project><PropertyGroup><ProjectGuid>$id</ProjectGuid><Name>NexPlc_Core</Name></PropertyGroup></Project>")
    foreach ($key in @('state','reason','session','projectGuid','gitHead','tree')) {
        $bad = $record.Clone()
        $bad[$key] = if ($key -eq 'projectGuid') { [guid]::NewGuid().ToString() } else { 'unknown' }
        Save-JsonFixture $pending $bad
        $rejected = $false
        try { & $tool -Checkout $checkout -AbandonCreation | Out-Null } catch { $rejected = $true }
        if (!$rejected -or !(Test-Path $pending) -or !(Test-Path $lease)) { throw "Unsafe acceptance: $key" }
    }
    Save-JsonFixture $pending $record
    $digest = Get-FixtureHash $pending
    $review = & $tool -Checkout $checkout -AbandonCreation
    if ($review.evidence.disposition -ne 'abandoned_core_creation') { throw 'Missing review.' }
    [IO.File]::WriteAllText($solution,'drift')
    $rejected = $false
    try { & $tool -Checkout $checkout -AbandonCreation -Approval $review.review -Reason 'stale' | Out-Null }
    catch { $rejected = $_.Exception.Message -match 'Explicit review' }
    if (!$rejected) { throw 'Stale review accepted.' }
    [IO.File]::WriteAllText($solution,'changed')
    $result = & $tool -Checkout $checkout -AbandonCreation -Approval $review.review -Reason 'offline fixture'
    if ((Test-Path $pending) -or (Test-Path $lease) -or (Get-FixtureHash $result.journalArchive) -ne $digest -or
        !(Test-Path $result.leaseArchive) -or !(Test-Path $result.receipt)) { throw 'Archive mismatch.' }
    Write-Output 'Historical Core disposition checks passed.'
} finally {
    $env:LOCALAPPDATA = $original
    if ((Test-Path $fixture) -and (Resolve-Path $fixture).Path -eq $fixture -and (Split-Path $fixture -Leaf) -match '^dev-recovery-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $fixture -Force -Recurse
    }
}
