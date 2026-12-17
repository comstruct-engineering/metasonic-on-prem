# Read-only: list the operations the live MetaSonic ScanView webservice offers,
# plus Version() and GetFeatureInfo(). Reads METASONIC_ENDPOINT from config.env.
# Run from the DocumentUploadPoC folder.
$ErrorActionPreference = 'Stop'
$here = (Get-Location).Path
[Environment]::CurrentDirectory = $here

$ep = $null
foreach ($line in Get-Content (Join-Path $here 'config.env')) {
    if ($line -match '^\s*METASONIC_ENDPOINT\s*=\s*(.+?)\s*$') { $ep = $Matches[1].Trim('"') }
}
if (-not $ep) { throw 'METASONIC_ENDPOINT not found in config.env' }
Write-Host ("Endpoint: " + $ep)

$wsdl = (Invoke-WebRequest -UseBasicParsing ($ep + '?singleWsdl')).Content
$ops = [regex]::Matches($wsdl, '<wsdl:operation name="(\w+)"') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
Write-Host ("Operations: " + @($ops).Count)
Write-Host (($ops) -join ' ')

$exe = Join-Path $here 'bin\Debug\MetasonicDocumentUploadPoC.exe'
if (Test-Path $exe) {
    Add-Type -AssemblyName System.ServiceModel
    $asm = [Reflection.Assembly]::LoadFrom($exe)
    $flags = [Reflection.BindingFlags]'Static,Public,NonPublic'
    $envType = $asm.GetType('MetasonicDocumentUploadPoC.DmsEnvironment')
    $helper = $asm.GetType('MetasonicDocumentUploadPoC.MetasonicInspectHelper')
    $envType.GetMethod('LoadDotEnvIfPresent', $flags).Invoke($null, @()) | Out-Null
    $client = $helper.GetMethod('CreateClient', $flags).Invoke($null, @(
        [System.ServiceModel.BasicHttpSecurityMode]::None,
        [System.ServiceModel.HttpClientCredentialType]::None, $null, $null, $null))
    $ld = $helper.GetMethod('Authenticate', $flags).Invoke($null, @($client))
    Write-Host ("Version: " + $client.Version([ref]$ld))
    Write-Host "FeatureInfo:"
    foreach ($f in @($client.GetFeatureInfo([ref]$ld))) { Write-Host ("  " + $f.Key + " = " + $f.Value) }
    try { $client.Close() } catch { $client.Abort() }
}
