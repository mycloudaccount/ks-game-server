# #155: compare ordinary start-up of the current head against a baseline binary built from another commit.
# Builds the baseline in a temporary worktree of this repository (removed afterwards), runs the same inventory tool
# against both builds (in-process routes, registrations and probes, plus the published packages over loopback) and
# reports any difference. Network off; no credentials.
#   powershell -NoProfile -File tools/StartupInventory/compare-baseline.ps1 [-Baseline d3d68a5] [-Expected file]
# -Expected (default expected-changes.txt beside this script, if present) lists reviewed differences, one per line as
# "<part> <=|=> <entry>". Each listed difference must occur exactly, and any difference not listed fails the comparison.
param([string]$Baseline = 'd3d68a5ae08a85b3b63572c9872ece4bb084950d', [string]$Expected = "$PSScriptRoot\expected-changes.txt")
# Native tools write progress to stderr, so failures are detected from exit codes rather than error records.
$ErrorActionPreference = 'Continue'
$repo = (Resolve-Path "$PSScriptRoot\..\..").Path
$work = Join-Path ([IO.Path]::GetTempPath()) ("ks-startup-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$baseTree = Join-Path $work 'baseline'
New-Item -ItemType Directory -Path $work | Out-Null
try {
    git -C $repo worktree add --detach $baseTree $Baseline 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "could not create the baseline worktree" }
    Copy-Item -Recurse "$repo\tools\StartupInventory" "$baseTree\tools\StartupInventory"
    $results = @{}
    foreach ($side in @(@{ Name = 'baseline'; Tree = $baseTree }, @{ Name = 'head'; Tree = $repo })) {
        $publish = Join-Path $work "$($side.Name)-publish"
        dotnet publish "$($side.Tree)\KingdomStackServer.Api" -c Release -o $publish --nologo -v q 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "publish failed for $($side.Name)" }
        $out = Join-Path $work "$($side.Name).json"
        dotnet run -c Release --project "$($side.Tree)\tools\StartupInventory" -- $out $publish 2>&1 | Where-Object { $_ -match '^inventory' } | ForEach-Object { "$($side.Name) $_" }
        if ($LASTEXITCODE -ne 0) { throw "inventory failed for $($side.Name)" }
        $results[$side.Name] = Get-Content $out -Raw | ConvertFrom-Json
    }
    $base = $results['baseline']; $head = $results['head']
    $failed = $false
    $allowed = @(if (Test-Path $Expected) { Get-Content $Expected | Where-Object { $_ -and -not $_.StartsWith('#') } })
    $seen = @()
    foreach ($part in 'routes', 'registrations', 'inProcess', 'packaged') {
        $diff = @(Compare-Object @($base.$part) @($head.$part) | ForEach-Object { "$part $($_.SideIndicator) $($_.InputObject)" })
        $unexpected = @($diff | Where-Object { $_ -notin $allowed })
        $seen += @($diff | Where-Object { $_ -in $allowed })
        if ($unexpected.Count -gt 0) {
            $failed = $true
            "DIFF $part"
            $unexpected | ForEach-Object { "  $_" }
        } elseif ($diff.Count -gt 0) {
            "EXPECTED $part ($(@($head.$part).Count) entries; $($diff.Count) reviewed difference(s))"
            $diff | ForEach-Object { "  $_" }
        } else { "SAME $part ($(@($head.$part).Count) entries)" }
    }
    foreach ($entry in $allowed) { if ($entry -notin $seen) { $failed = $true; "MISSING expected difference: $entry" } }
    if ($base.storageCalls -ne 0 -or $head.storageCalls -ne 0) { $failed = $true; "DIFF storage calls baseline=$($base.storageCalls) head=$($head.storageCalls)" } else { "SAME storage calls (0)" }
    if ($failed) { "BASELINE COMPARISON FAILED"; exit 1 } else { "BASELINE COMPARISON PASS (baseline $($Baseline.Substring(0, 7)) vs head $((git -C $repo rev-parse --short HEAD)))" }
}
finally {
    git -C $repo worktree remove --force $baseTree 2>&1 | Out-Null
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
