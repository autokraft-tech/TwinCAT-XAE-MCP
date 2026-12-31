param(
    [Parameter(Mandatory=$true)][Alias('Checkout')][string]$Worktree,
    [Parameter(Mandatory=$true)][string]$DaemonExe,
    [Parameter(Mandatory=$true)][string]$Profile,
    [Parameter(Mandatory=$true)][string]$TaskName,
    [Parameter(Mandatory=$true)][string]$Pipe,
    [Parameter(Mandatory=$true)][string[]]$WriteRoots,
    [int[]]$WriteTypes = @(604),
    [switch]$Library,
    [string]$AuthorizedBranch,
    [string]$ResumeAudit,
    [string]$RootManifest
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'write-root-validation.ps1')
. (Join-Path $PSScriptRoot 'git-checkout.ps1')
$Worktree = (Resolve-Path -LiteralPath $Worktree).Path
$DaemonExe = (Resolve-Path -LiteralPath $DaemonExe).Path
$Profile = [IO.Path]::GetFullPath($Profile)
$commonGit = & git -C $Worktree rev-parse --path-format=absolute --git-common-dir
if ($LASTEXITCODE -ne 0 -or [IO.Path]::GetFileName([string]$commonGit) -ne '.git') { throw 'Cannot identify the protected primary checkout.' }
$production = Split-Path -Parent ([IO.Path]::GetFullPath([string]$commonGit))
$singleCheckout = $Worktree -eq $production
if ($singleCheckout) {
    $gitIdentity = Get-XaeGitIdentity $Worktree
    if (-not $AuthorizedBranch -or $gitIdentity.branch -cne $AuthorizedBranch) { throw 'Authorize the exact current non-main branch with -AuthorizedBranch.' }
} elseif ($Worktree.StartsWith($production + '\', [StringComparison]::OrdinalIgnoreCase) -or
    -not (Test-Path -LiteralPath (Join-Path $Worktree '.git') -PathType Leaf)) { throw 'Expected the fixed checkout or an explicitly authorized legacy linked worktree.' }
if ($DaemonExe -like '*\bin\Release\*') { throw 'Use a separate Dev build, never production Release.' }
if (Test-Path -LiteralPath $Profile) { throw 'Do not overwrite a startup profile. Review/create a new task.' }
$solution = Join-Path $Worktree 'MySPT_Machine\MySPT_Machine.sln'
$projectName = 'MySPT_Machine'
if ($Library) {
    if (-not $singleCheckout) { throw 'Library Dev requires the fixed checkout.' }
    $projectName = 'NexPlcLibraries'
    $solution = Join-Path $Worktree 'NexPlcLibraries.sln'
    if (-not $RootManifest -and -not (Test-Path -LiteralPath (Join-Path $Worktree 'NexPlcLibraries\NexPlcLibraries.plcproj') -PathType Leaf)) { throw 'Library PLC project missing.' }
}
if (-not (Test-Path -LiteralPath $solution)) { throw 'Expected NexPlc solution missing.' }
$gitState = & git -C $Worktree status --porcelain=v1 --untracked-files=all
if ($LASTEXITCODE -ne 0) { throw 'Cannot verify checkout.' }
if ($ResumeAudit) {
    if (!$Library -or !$singleCheckout -or !$RootManifest -or $ResumeAudit -cnotmatch '^[0-9a-f]{64}:[0-9a-f]{64}\z') {
        throw 'Expected pinned library policy and baseline SHA-256.'
    }
    $entry = (ConvertFrom-Json -InputObject $RootManifest).roots
    if ($entry.Count -ne 1 -or $entry[0].actions -ccontains 'create') { throw 'Resume only the existing audited root.' }
    $key = [Security.Cryptography.SHA256]::Create()
    try { $repo = [BitConverter]::ToString($key.ComputeHash([Text.Encoding]::UTF8.GetBytes($Worktree.ToUpperInvariant()))).Replace('-','').ToLowerInvariant() }
    finally { $key.Dispose() }
    $source,$digest = $ResumeAudit.Split(':')
    $history = Join-Path $env:LOCALAPPDATA "NexPlcXaeMcp\save-audits\$repo"
    $file = Join-Path $history "sessions\$source\baseline.json"
    if ((Get-FileHash -LiteralPath $file).Hash -ne $digest -or
        @(Get-ChildItem -LiteralPath $history -Recurse -Filter pending.json -File).Count) { throw 'Invalid or pending source baseline.' }
    $base = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($base.policyHash -cne $source -or $base.gitHead.Trim() -cne $gitIdentity.head -or $base.solution -ne $solution -or
        (Split-Path -Parent $base.archive) -ne (Split-Path -Parent $file) -or
        (Get-FileHash -LiteralPath $base.archive).Hash -ne $base.archiveHash) { throw 'Source archive mismatch.' }
    $audit = Get-Content -LiteralPath $base.archive -Raw -Encoding UTF8 | ConvertFrom-Json
    if (!$audit.saved -or !$audit.safe -or $audit.rootId -cne $entry[0].rootId -or $audit.tree -cne $entry[0].tree -or
        $audit.state -cne 'completed_and_audited') { throw 'Unverified predecessor.' }
} elseif ($gitState) { throw 'New task requires a clean worktree. Preserve existing changes.' }
if ($TaskName -notmatch '^NexPlcXae-Dev-[A-Za-z0-9_-]+$' -or $Pipe -notmatch '^nexplc-p4-dev-[A-Za-z0-9_-]+$') { throw 'Invalid Dev task/pipe name.' }
# Unicode is expressed as codepoints so Windows PowerShell 5 can read this script without a BOM.
$plcRoot = 'TIPC^MainPLC^MainPLC' + [char]0x9879 + [char]0x76EE
if ($Library) { $plcRoot = 'TIPC^NexPlcLibraries^NexPlcLibraries' + [char]0x9879 + [char]0x76EE }
if ($RootManifest) {
    if (-not $Library -or -not $singleCheckout) { throw 'Manifest requires pinned library checkout.' }
    $null = Get-XaeManifestPolicy $RootManifest $solution
    foreach ($entry in (ConvertFrom-Json -InputObject $RootManifest).roots) {
        if ($entry.actions -ccontains 'create' -and ($WriteRoots.Count -ne 1 -or
            (Test-Path -LiteralPath (Join-Path $Worktree $entry.rootId)))) { throw 'Expected one absent PLC root.' }
    }
}
foreach ($root in $WriteRoots) {
    Assert-XaeWriteRoot $root $plcRoot $solution $RootManifest
}
if (-not $WriteRoots.Count -or -not $WriteTypes.Count) { throw 'Explicit startup object and type scope required.' }
$allowed = @(604,609,606,605,615)
if ($Library) { $allowed += @(601,603,610,611,612,613,614,618,654,655) }
foreach ($type in $WriteTypes) { if ($type -notin $allowed) { throw 'Unsupported type; ALIAS remains disabled.' } }
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$sessionId = (Get-Process -Id $PID).SessionId
if ($sessionId -eq 0) { throw 'Interactive user session required.' }
$profileData = [ordered]@{
    taskName=$TaskName; userSid=$sid; sessionId=$sessionId
    env=[ordered]@{
        TE1000_DAEMON_EXE=$DaemonExe; TE1000_DAEMON_PIPE=$Pipe; TE1000_DAEMON_AUTOSTART='0'
        TE1000_SESSION_MODE='createOnce'; TE1000_PROGID='TcXaeShell.DTE.17.0'; TE1000_XAE_VERSION='3.1.4026.20'
        TE1000_MCP_SOLUTION_PATH=$solution; TE1000_WRITE_SOLUTION_PATH=$solution
        TE1000_WRITE_ROOTS=($WriteRoots -join ';'); TE1000_PLC_WRITE_TYPES=($WriteTypes -join ';')
        TE1000_PROJECT_NAME=$projectName; TE1000_PLC_ROOT=$plcRoot
        TE1000_OWNER_SID=$sid; TE1000_OWNER_SESSION_ID=[string]$sessionId; TE1000_DIALOG_AUTODISMISS='0'
        TE1000_DAEMON_LOG=([IO.Path]::ChangeExtension($Profile, '.daemon.log'))
    }
}
if ($ResumeAudit) { $profileData.env.TE1000_RESUME_AUDIT = $ResumeAudit }
if ($RootManifest) { $profileData.env.TE1000_ROOT_MANIFEST = $RootManifest }
$parent = Split-Path -Parent $Profile
if ($singleCheckout) {
    $profileData.env.TE1000_GIT_WORKFLOW = 'single-checkout'
    $profileData.env.TE1000_GIT_CHECKOUT = $gitIdentity.root
    $profileData.env.TE1000_GIT_BRANCH = $gitIdentity.branch
    $profileData.env.TE1000_GIT_HEAD = $gitIdentity.head
}
if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent | Out-Null }
$json = $profileData | ConvertTo-Json -Depth 8
$bytes = [Text.UTF8Encoding]::new($false).GetBytes($json)
$stream = [IO.File]::Open($Profile, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
[pscustomobject]@{profile=$Profile; task=$TaskName; solution=$solution; scope=$WriteRoots; types=$WriteTypes; installed=$false} | ConvertTo-Json -Depth 5
