[CmdletBinding(DefaultParameterSetName = 'Indexed')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Indexed')][string]$FrozenRuntime,
    [Parameter(Mandatory, ParameterSetName = 'Byte')][string]$ByteBaselineHarness,
    [Parameter(Mandatory)][string]$TimingHarness,
    [Parameter(Mandatory)][string]$Manifest,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Fixture = 'unc:byte-near-5gb',
    [switch]$Workflows,
    [switch]$Appends,
    [switch]$Contention,
    [string]$DashboardPeerManifest
)

$ErrorActionPreference = 'Stop'
$bytePair = $PSCmdlet.ParameterSetName -eq 'Byte'
$baselinePath = (Resolve-Path -LiteralPath $(if ($bytePair) { $ByteBaselineHarness } else { $FrozenRuntime })).Path
$timingPath = (Resolve-Path -LiteralPath $TimingHarness).Path
$manifestPath = (Resolve-Path -LiteralPath $Manifest).Path
$resultsPath = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $resultsPath) {
    throw 'Use a new local output directory for each paired run.'
}
$variant, $label = $Fixture.Split(':', 2)
if ($variant -notin @('local', 'unc') -or [string]::IsNullOrWhiteSpace($label)) {
    throw 'Specify a storage-qualified fixture label.'
}
$manifestData = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
$pair = @($manifestData.files | Where-Object { $_.local.label -eq $label })
if ($pair.Count -ne 1 -or $null -eq $pair[0].$variant -or $pair[0].local.sha256 -ne $pair[0].$variant.sha256) {
    throw 'The selected fixture pair is unavailable or its recorded hashes differ.'
}
$source = $pair[0].$variant
if ($Appends -and ($Workflows -or $Contention -or $variant -ne 'local')) {
    throw 'Append timing uses its own scenario and a local fixture.'
}
if ($Contention -and $Workflows) {
    throw 'Contention uses its own scenario.'
}
$peerManifestPath = if ($DashboardPeerManifest) { (Resolve-Path -LiteralPath $DashboardPeerManifest).Path } else { $null }
if ($peerManifestPath -and ($Appends -or $Contention -or $Workflows)) {
    throw 'Dashboard scale uses its own scenario.'
}
$dashboardInputs = @()
if ($peerManifestPath) {
    $small = @($manifestData.files | Where-Object { $_.local.label -eq 'byte-small' })
    $peerPaths = @(Get-Content -LiteralPath $peerManifestPath -Raw | ConvertFrom-Json)
    if ($small.Count -ne 1 -or $peerPaths.Count -notin @(9, 99)) {
        throw 'Use the private dashboard peer manifest generated from the frozen small fixture.'
    }
    $dashboardInputs = @($peerPaths | ForEach-Object { @{ path = $_; sha256 = $small[0].$variant.sha256 } })
}
$scenario = if ($Appends) { 'ui-byte-append-timing' } elseif ($Workflows -and $bytePair) { 'ui-byte-workflow-diagnostic' }
    elseif ($Workflows) { 'ui-byte-workflow-timing' }
    elseif ($Contention) { 'ui-byte-contention' } elseif ($peerManifestPath) { 'ui-byte-dashboard-scale' } else { 'ui-byte-jump-timing' }

New-Item -ItemType Directory -Path $resultsPath | Out-Null
$baseline = Join-Path $resultsPath 'baseline'
$candidate = Join-Path $resultsPath 'candidate'
foreach ($path in @($baseline, $candidate)) {
    New-Item -ItemType Directory -Path $path | Out-Null
    $harness = if ($bytePair -and $path -eq $baseline) { $baselinePath } else { $timingPath }
    Copy-Item -Path (Join-Path $harness '*') -Destination $path -Recurse
}
if (-not $bytePair) {
    foreach ($assembly in @('WeezTail.dll', 'LogReader.Infrastructure.dll', 'LogReader.Core.dll', 'CommunityToolkit.Mvvm.dll')) {
        Copy-Item -LiteralPath (Join-Path $baselinePath $assembly) -Destination $baseline -Force
    }
}
$baselineHash = (Get-FileHash -LiteralPath (Join-Path $baseline 'WeezTail.dll')).Hash
$candidateHash = (Get-FileHash -LiteralPath (Join-Path $candidate 'WeezTail.dll')).Hash
if ($baselineHash -eq $candidateHash) {
    throw 'The baseline and candidate application binaries must differ.'
}

function Test-FrozenFixture {
    $inputs = @($source) + $dashboardInputs
    if ($Contention) {
        $root = [IO.Path]::GetPathRoot($source.path)
        $inputs += @($manifestData.files | ForEach-Object { $_.$variant } | Where-Object {
            $_ -and $_.label -ne $source.label -and [IO.Path]::GetPathRoot($_.path) -eq $root
        } | Sort-Object bytes -Descending | Select-Object -First 4)
        if ($inputs.Count -ne 5) { throw 'Four peer fixtures are required for contention.' }
    }
    foreach ($fixture in $inputs) {
        $actual = (Get-FileHash -LiteralPath $fixture.path).Hash
        if ($actual -ne $fixture.sha256) {
            throw 'The fixture content differs from the frozen byte matrix.'
        }
    }
}

function Get-Median([double[]]$Values) {
    $ordered = @($Values | Sort-Object)
    $middle = [int][Math]::Floor($ordered.Count / 2)
    if ($ordered.Count % 2 -eq 1) { return $ordered[$middle] }
    return ($ordered[$middle - 1] + $ordered[$middle]) / 2
}

$summaries = [Collections.Generic.List[object]]::new()
for ($round = 1; $round -le 2; $round++) {
    Test-FrozenFixture
    $observations = [Collections.Generic.List[object]]::new()
    for ($number = 1; $number -le 7; $number++) {
        $runs = if (($round + $number) % 2 -eq 0) { @('baseline', 'candidate') } else { @('candidate', 'baseline') }
        $samples = @{}
        foreach ($mode in $runs) {
            $runtime = if ($mode -eq 'baseline') { $baseline } else { $candidate }
            $samplePath = Join-Path $resultsPath ('session-{0}-pair-{1}-{2}.json' -f $round, $number, $mode)
            $navigation = if ($bytePair) { 'candidate' } else { $mode }
            $sampleArguments = @($scenario, $navigation, $manifestPath, $Fixture)
            if ($peerManifestPath) { $sampleArguments += $peerManifestPath }
            & dotnet (Join-Path $runtime 'LogReader.Tests.dll') @sampleArguments $samplePath
            if ($LASTEXITCODE -ne 0) {
                throw "The $mode timing process failed in session $round, pair $number."
            }
            $sample = Get-Content -LiteralPath $samplePath -Raw | ConvertFrom-Json
            if ($sample.fixtureSha256 -ne $source.sha256 -or $sample.fixtureBytes -ne $source.bytes -or $sample.milestones.renderedJump -le 0) {
                throw 'A measurement did not verify the selected fixture and rendered destination.'
            }
            $samples[$mode] = $sample.milestones
        }
        if (-not $samples.baseline.renderedRowsSha256 -or
            $samples.baseline.renderedRowsSha256 -ne $samples.candidate.renderedRowsSha256) {
            throw 'The rendered destination and adjacent rows differ in the paired run.'
        }
        $saved = $samples.baseline.renderedJump - $samples.candidate.renderedJump
        $observations.Add([pscustomobject]@{
            pair = $number
            order = $runs
            baseline = $samples.baseline
            candidate = $samples.candidate
            savedMilliseconds = $saved
            improvementPercent = 100 * $saved / $samples.baseline.renderedJump
        })
        Write-Output ('Session {0} pair {1} completed' -f $round, $number)
    }
    Test-FrozenFixture
    $summaries.Add([pscustomobject]@{
        session = $round
        baselineMedianMilliseconds = Get-Median @($observations | ForEach-Object { $_.baseline.renderedJump })
        candidateMedianMilliseconds = Get-Median @($observations | ForEach-Object { $_.candidate.renderedJump })
        pairedMedianMillisecondsSaved = Get-Median @($observations.savedMilliseconds)
        pairedMedianImprovementPercent = Get-Median @($observations.improvementPercent)
        observations = $observations
    })
}

[pscustomobject]@{
    fixture = $Fixture
    fixtureBytes = $source.bytes
    fixtureSha256 = $source.sha256
    scenario = $scenario
    baselineNavigation = if ($bytePair) { 'byte' } else { 'indexed' }
    baselineApplicationSha256 = $baselineHash
    candidateApplicationSha256 = $candidateHash
    cacheCondition = 'Uncontrolled OS and SMB caches. Each session starts after fixture verification. No application warmup.'
    sessions = $summaries
} | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $resultsPath 'paired-jumps.json') -Encoding utf8
