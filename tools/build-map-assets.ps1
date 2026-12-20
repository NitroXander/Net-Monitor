# Regenerates the world map assets embedded in NetMonitor.App from Natural Earth (public domain).
#   world.map      one polygon ring per line: "lon,lat lon,lat ..." (110m outlines, 1 decimal)
#   countries.csv  iso2,lat,lon,name (label points from the 50m dataset, which includes small countries)
$ErrorActionPreference = 'Stop'
$base = 'https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson'
$assets = Join-Path $PSScriptRoot '..\src\NetMonitor.App\Assets'
New-Item -ItemType Directory -Force $assets | Out-Null
$inv = [Globalization.CultureInfo]::InvariantCulture

function Get-GeoJson($name) {
    $file = Join-Path $env:TEMP $name
    if (-not (Test-Path $file)) { Invoke-WebRequest "$base/$name" -OutFile $file -UseBasicParsing }
    Get-Content $file -Raw -Encoding UTF8 | ConvertFrom-Json
}

$outlines = Get-GeoJson 'ne_110m_admin_0_countries.geojson'
$lines = New-Object System.Collections.Generic.List[string]
foreach ($feature in $outlines.features) {
    $geometry = $feature.geometry
    if ($geometry.type -eq 'Polygon') { $polygons = @(, $geometry.coordinates) } else { $polygons = $geometry.coordinates }
    foreach ($polygon in $polygons) {
        foreach ($ring in $polygon) {
            $points = foreach ($p in $ring) { '{0},{1}' -f ([Math]::Round([double]$p[0], 1)).ToString($inv), ([Math]::Round([double]$p[1], 1)).ToString($inv) }
            $deduped = New-Object System.Collections.Generic.List[string]
            foreach ($pt in $points) { if ($deduped.Count -eq 0 -or $deduped[$deduped.Count - 1] -ne $pt) { $deduped.Add($pt) } }
            if ($deduped.Count -ge 3) { $lines.Add($deduped -join ' ') }
        }
    }
}
[IO.File]::WriteAllLines((Join-Path $assets 'world.map'), $lines)

$labels = Get-GeoJson 'ne_50m_admin_0_countries.geojson'
$rows = foreach ($feature in $labels.features) {
    $p = $feature.properties
    $iso = if ($p.ISO_A2_EH -and $p.ISO_A2_EH -ne '-99') { $p.ISO_A2_EH } else { $p.ISO_A2 }
    if (-not $iso -or $iso -eq '-99') { continue }
    '{0},{1},{2},{3}' -f $iso, ([double]$p.LABEL_Y).ToString('0.###', $inv), ([double]$p.LABEL_X).ToString('0.###', $inv), ($p.NAME -replace ',', '')
}
[IO.File]::WriteAllLines((Join-Path $assets 'countries.csv'), ($rows | Sort-Object -Unique))

"world.map: {0} rings, {1:N0} bytes" -f $lines.Count, (Get-Item (Join-Path $assets 'world.map')).Length
"countries.csv: {0} countries" -f @($rows).Count
