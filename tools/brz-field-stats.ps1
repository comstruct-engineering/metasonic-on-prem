# Summarises a `run.bat dms-list <DocClassID> <file.csv>` export of a booking document class.
# Read-only: it only reads the CSV. Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\brz-field-stats.ps1 brz-buchungen.csv [top]
# Output: per field how often it is filled on booked documents (Belegnummer set) and its most common values,
# plus invoices that appear on more than one booked document (split bookings).
param([Parameter(Mandatory = $true)][string]$Csv, [int]$Top = 5)

$rows = Import-Csv -Path $Csv -Delimiter ';' -Encoding UTF8
if (-not $rows) { "No rows in $Csv"; exit 1 }
$cols = $rows[0].PSObject.Properties.Name
function Col([string]$label) { $cols | Where-Object { $_ -match (':' + [regex]::Escape($label) + '$') } | Select-Object -First 1 }

$cBeleg = Col 'Belegnummer'
$booked = if ($cBeleg) { @($rows | Where-Object { $_.$cBeleg -and $_.$cBeleg.Trim() }) } else { @() }
"Documents: $($rows.Count) | booked (Belegnummer set): $($booked.Count)"
if ($booked.Count -eq 0) { "No booked documents in this sample - export more rows (DMS_LIST_MAX_RESULTS)."; exit 0 }
""
"=== Fields on booked documents: filled count | distinct | top values ==="
foreach ($c in $cols) {
    if ($c -eq 'DocID') { continue }
    $vals = @($booked | ForEach-Object { $_.$c } | Where-Object { $_ -and $_.Trim() })
    if ($vals.Count -eq 0) { continue }
    $groups = @($vals | Group-Object | Sort-Object Count -Descending)
    $topVals = ($groups | Select-Object -First $Top | ForEach-Object {
        $n = $_.Name; if ($n.Length -gt 28) { $n = $n.Substring(0, 28) + '~' }; "$n ($($_.Count))" }) -join ' | '
    "{0,-42} {1,4}/{2,-4} {3,4}  {4}" -f $c, $vals.Count, $booked.Count, $groups.Count, $topVals
}

$cRe = Col 'Rechnungsnummer'; $cAdr = Col 'Adressnummer'
if ($cRe -and $cAdr) {
    ""
    "=== Invoices on more than one booked document (split bookings?) ==="
    $cG = Col 'Gegenkontonummer'; $cK = Col 'Kostenstellennummer'; $cB = Col 'Betrag'; $cSH = Col 'Soll/Haben'
    $multi = @($booked | Where-Object { $_.$cRe } | Group-Object { $_.$cAdr + ' / ' + $_.$cRe } | Where-Object { $_.Count -gt 1 })
    "Found: $($multi.Count)"
    foreach ($g in ($multi | Select-Object -First 5)) {
        "  Kreditor/RE " + $g.Name + ": " + (($g.Group | ForEach-Object { 'DocID ' + $_.DocID + ' GK ' + $_.$cG + ' KSt ' + $_.$cK + ' ' + $_.$cSH + ' ' + $_.$cB }) -join '; ')
    }
}
