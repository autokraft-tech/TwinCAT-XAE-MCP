# Read-only inspection of existing XAE-generated files; never creates PLC XML.
function Get-XaeManifestPolicy([string]$Json, [string]$Solution, [switch]$SkipFiles) {
    $doc = ConvertFrom-Json -InputObject $Json
    if ($doc.version -is [string] -or $doc.version -ne 2 -or $doc.roots -isnot [array] -or
        $doc.roots.Count -lt 1 -or $doc.roots.Count -gt 4 -or @($doc.PSObject.Properties).Count -ne 2) { throw 'Invalid root manifest.' }
    $seen = @{}
    [string[]]$rows = foreach ($r in $doc.roots) {
        $id = $r.rootId
        if (@($r.PSObject.Properties).Count -ne 7 -or $id -cnotmatch '^NexPlc_(Core|Components|Process|Simulation)\z' -or
            $seen.ContainsKey($id) -or $r.manager -cne 'NexPlcLibraries' -or $r.project -cne "$id/$id.plcproj" -or
            $r.tree -cnotmatch ('^TIPC\^' + $id + '\^[\p{L}\p{N}_-]+\z') -or $r.actions -isnot [array] -or
            $r.configuration -cnotmatch '^[A-Za-z0-9_(). -]+\z' -or $r.platform -cnotmatch '^[A-Za-z0-9_(). -]+\z') { throw 'Invalid library root.' }
        $seen[$id] = $true
        [string[]]$rights = $r.actions
        if ($rights -cnotcontains 'read' -or @($rights | Where-Object { $_ -cnotin @('read','write','build','export','create','generated') }).Count -or
            @($rights | Select-Object -Unique).Count -ne $rights.Count) { throw 'Invalid root actions.' }
        $generated = $rights -ccontains 'generated'
        if ($generated -and $rights -cnotcontains 'create') { throw 'Generated metadata requires creation.' }
        if ($rights -ccontains 'create') {
            if ($doc.roots.Count -ne 1 -or $rights.Count -ne (2 + [int]$generated)) { throw 'Creation requires exactly one read/create root.' }
        } elseif (-not $SkipFiles) {
            $file = Join-Path (Split-Path -Parent $Solution) $r.project
            foreach ($path in @($file, (Split-Path -Parent $file))) {
                if ((Get-Item -LiteralPath $path -ErrorAction Stop).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked PLC root.' }
            }
            if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw 'Missing PLC project.' }
        }
        [Array]::Sort($rights, [StringComparer]::Ordinal)
        @($id,$r.manager,$r.tree,$r.project,$r.configuration,$r.platform,($rights -join ',')) -join '|'
    }
    [Array]::Sort($rows, [StringComparer]::Ordinal)
    "TE1000_ROOT_MANIFEST=2`n" + ($rows -join "`n") + "`n"
}

function Assert-XaeWriteRoot([string]$Root, [string]$PlcRoot, [string]$Solution, [string]$RootManifest) {
    if ($RootManifest) {
        $creation = @((ConvertFrom-Json -InputObject $RootManifest).roots | Where-Object { $_.actions -ccontains 'create' })
        if ($creation.Count -eq 1 -and $Root -ceq ('TIPC^' + $creation[0].rootId)) { return }
        $selected = @((ConvertFrom-Json -InputObject $RootManifest).roots | Where-Object {
            $_.actions -ccontains 'write' -and $Root.StartsWith(($_.tree + '^'), [StringComparison]::Ordinal)
        })
        if ($selected.Count -ne 1) { throw 'No unique writable library root.' }
        $PlcRoot = $selected[0].tree
        if ($Root.Substring($PlcRoot.Length) -cmatch '^\^(ProjectInfo|POUs|DUTs|GVLs)\z') { return }
    }
    $prefix = $PlcRoot + '^'
    if (-not $Root.StartsWith($prefix, [StringComparison]::Ordinal) -or $Root.Split('^').Count -gt 64 -or $Root.Contains('_Libraries')) {
        throw 'Use exact object paths in startup write roots.'
    }
    $parts = $Root.Substring($prefix.Length).Split('^')
    if ([IO.Path]::GetFileName($Solution) -ceq 'NexPlcLibraries.sln') {
        if ((-not $RootManifest -and $PlcRoot -cne ('TIPC^NexPlcLibraries^NexPlcLibraries' + [char]0x9879 + [char]0x76EE)) -or
            $Root.Substring($prefix.Length) -cnotmatch '^(POUs|DUTs|GVLs)(\^[A-Za-z_][A-Za-z0-9_]*)+\z') { throw 'Invalid library target.' }
        return
    }
    if ($parts.Count -lt 2 -or $parts[0] -notin @('03_POUs','01_DUTs','04_GVLs')) { throw 'Invalid code root.' }
    foreach ($part in $parts) {
        if ($part -cnotmatch '^[A-Za-z0-9_]+$') { throw 'Invalid object path segment.' }
    }
    $base = Join-Path (Split-Path -Parent $Solution) 'MainPLC'
    for ($i = 0; $i -lt $parts.Count; $i++) {
        $base = Join-Path $base $parts[$i]
        if (Test-Path -LiteralPath $base -PathType Container) {
            if ($i -eq $parts.Count - 1) { throw 'Folder-level write authorization is disabled.' }
            continue
        }
        $pouFile = $base + '.TcPOU'
        if (Test-Path -LiteralPath $pouFile -PathType Leaf) {
            $xml = New-Object Xml.XmlDocument
            $xml.XmlResolver = $null
            $xml.Load($pouFile)
            $pou = $xml.SelectSingleNode('/TcPlcObject/POU')
            if (-not $pou -or $pou.GetAttribute('Name') -cne $parts[$i] -or $pou.SelectSingleNode('Declaration').InnerText -notmatch '^\s*FUNCTION_BLOCK\b') { throw 'Expected an existing FB.' }
            if ($i -eq $parts.Count - 1) { return }
            $folders = @($parts[($i + 1)..($parts.Count - 1)])
            $methodName = $folders[-1]
            $folderPath = ''
            for ($j = 0; $j -lt $folders.Count - 1; $j++) {
                $matches = @($pou.SelectNodes('Folder') | Where-Object { $_.GetAttribute('Name') -ceq $folders[$j] -and $_.GetAttribute('FolderPath') -ceq $folderPath })
                if ($matches.Count -ne 1) { throw 'Method folder chain is not present in the owning FB.' }
                $folderPath += $folders[$j] + '\'
            }
            $methods = @($pou.SelectNodes('Method') | Where-Object { $_.GetAttribute('Name') -ceq $methodName -and $_.GetAttribute('FolderPath') -ceq $folderPath })
            if ($methods.Count -ne 1) { throw 'Exact existing Method is required.' }
            return
        }
    }
    # Preserve the existing shallow creation scopes; deep scopes require an existing FB/Method.
    if ($parts.Count -gt 3 -or ($parts[1..($parts.Count - 1)] | Where-Object { $_ -cnotmatch '^[A-Za-z_][A-Za-z0-9_]*$' })) {
        throw 'Deep write roots must identify an existing FB or Method.'
    }
}
