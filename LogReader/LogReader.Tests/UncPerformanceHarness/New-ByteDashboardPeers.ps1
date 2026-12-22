param(
    [Parameter(Mandatory)][string]$Manifest,
    [Parameter(Mandatory)][ValidateSet('local', 'unc')][string]$Storage,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$data = Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json
$entry = @($data.files | Where-Object { $_.local.label -eq 'byte-small' })
if ($entry.Count -ne 1 -or $null -eq $entry[0].$Storage -or $entry[0].local.sha256 -ne $entry[0].$Storage.sha256) {
    throw 'Use the frozen small fixture and its byte-identical storage control.'
}
$source = $entry[0].$Storage
if ((Get-FileHash -LiteralPath $source.path).Hash -ne $source.sha256) {
    throw 'The small fixture differs from the frozen byte matrix.'
}
$output = [IO.Path]::GetFullPath($OutputDirectory)
if ($output.StartsWith('\\') -or (Test-Path -LiteralPath $output)) {
    throw 'Use a new local directory for the private peer manifests.'
}
$fixtureParent = Split-Path -LiteralPath $source.path
$peerDirectory = Join-Path $fixtureParent ('DashboardPeers-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $output | Out-Null
New-Item -ItemType Directory -Path $peerDirectory | Out-Null

$peers = [Collections.Generic.List[string]]::new()
for ($index = 1; $index -le 99; $index++) {
    $copy = Join-Path $peerDirectory ('peer-{0:000}.log' -f $index)
    [IO.File]::Copy($source.path, $copy)
    if ((Get-FileHash -LiteralPath $copy).Hash -ne $source.sha256) {
        throw 'A dashboard peer copy differed from the frozen small fixture.'
    }
    $peers.Add($copy)
}
ConvertTo-Json -InputObject ($peers.GetRange(0, 9).ToArray()) | Set-Content -LiteralPath (Join-Path $output 'peers-10.private.json') -Encoding utf8
ConvertTo-Json -InputObject ($peers.ToArray()) | Set-Content -LiteralPath (Join-Path $output 'peers-100.private.json') -Encoding utf8
