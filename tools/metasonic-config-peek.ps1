# Read-only: show MetaSonic configuration documents (e.g. doc class "Kontierung")
# and the index fields of the newest document that the system sent into a workflow.
# Calls only: Login, GetDocClasses, Search, GetOutboxMails, GetMailDocuments.
# Run from the DocumentUploadPoC folder.
param(
    [string]$ConfigClassId = '90000022',
    [int]$MaxDocs = 30,
    [switch]$SkipWorkflowDoc,
    [switch]$SkipConfig,
    [string]$MailId = '',
    [int]$WorkflowId = 0
)
$ErrorActionPreference = 'Stop'
$here = (Get-Location).Path
[Environment]::CurrentDirectory = $here
$exe = Join-Path $here 'bin\Debug\MetasonicDocumentUploadPoC.exe'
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
$ns = 'DmsFormular1.ScanviewWebservice.'

# Field names of all doc classes (ID -> Name)
$names = @{}
$classNames = @{}
function Walk($classes) {
    foreach ($c in @($classes)) {
        if ($null -eq $c) { continue }
        $classNames[$c.ID] = $c.Name
        foreach ($f in @($c.FieldList)) { if ($f -and $f.ID -and -not $names.ContainsKey($f.ID)) { $names[$f.ID] = $f.Name } }
        Walk $c.ChildClassList
    }
}
Walk ($client.GetDocClasses([ref]$ld, $true, $false, $false))

function Show-Doc($d) {
    if ($null -eq $d) { return }
    $cn = ''; if ($d.DocClassID) { $cn = $classNames[[string]$d.DocClassID] }
    Write-Host ("--- Doc " + $d.ID + " | Class " + $d.DocClassID + " (" + $cn + ") | InWorkflow=" + $d.InWorkflow + " Done=" + $d.InWorkflowDone + " | created " + $d.CreationDate + " by " + $d.CreatorName)
    foreach ($f in @($d.FieldList)) {
        if ($f -and -not [string]::IsNullOrWhiteSpace($f.Value)) {
            $n = $f.Name; if (-not $n -and $f.ID) { $n = $names[[string]$f.ID] }
            Write-Host ("    " + $f.ID + "  " + $n + " = " + $f.Value)
        }
    }
}

if (-not $SkipConfig) {
Write-Host ("=== Documents in class " + $ConfigClassId + " (" + $classNames[$ConfigClassId] + ") ===")
$ops = New-Object ($ns + 'RequestSearchOperators')
$ops.MaxResults = $MaxDocs
$ops.OrSearch = $true
$ops.RecursiveDocClassSearch = $false
$empty = [Array]::CreateInstance($asm.GetType($ns + 'RequestField'), 0)
$docs = @($client.Search([ref]$ld, $ConfigClassId, '', '', $empty, $ops, $false, $false, $false))
Write-Host ("Found " + $docs.Count)
foreach ($d in $docs) { Show-Doc $d }
}

if ($MailId) {
    Write-Host ("=== Documents of workflow mail " + $MailId + " ===")
    $wd = @($client.GetMailDocuments([ref]$ld, $MailId, $false, $false, $false, $true, $false, $WorkflowId, $null, $null))
    Write-Host ("Found " + $wd.Count)
    foreach ($d in $wd) { Show-Doc $d }
}
elseif (-not $SkipWorkflowDoc) {
    Write-Host ""
    Write-Host "=== Newest system workflow mail and its document ==="
    $mails = @($client.GetOutboxMails([ref]$ld, $false) | Where-Object { $_.IsWorkflowMail })
    $m = $mails | Sort-Object { try { [datetime]::Parse($_.SendDate, [Globalization.CultureInfo]'de-DE') } catch { [datetime]::MinValue } } -Descending | Select-Object -First 1
    if ($m) {
        Write-Host ("Mail " + $m.ID + " | " + $m.SendDate + " | " + $m.Subject + " | Station=" + $m.StationOrRecipient + " | WfID=" + $m.WorkflowID)
        $wd = @($client.GetMailDocuments([ref]$ld, $m.ID, $false, $false, $false, $true, $m.UseExternalWorkFlow, [int]$m.WorkflowID, $m.WorkflowTaskID, $m.WorkflowProcID))
        foreach ($d in $wd) { Show-Doc $d }
    }
}
try { $client.Close() } catch { $client.Abort() }
