# Read-only look at MetaSonic workflow mails of the configured webservice user.
# Uses the already built MetasonicDocumentUploadPoC.exe (no rebuild, no config change).
# Calls only: Login, GetInboxMails, GetOutboxMails, GetWorkflowState.
# Never calls GetMail, ContinueWorkflow, SetWorkflowState, DeleteMail or any Save*.
#
# Usage (from the DocumentUploadPoC folder):
#   powershell -NoProfile -ExecutionPolicy Bypass -File <path>\metasonic-workflow-peek.ps1 [-Max 15] [-DocIds 442385,442424]
param(
    [int]$Max = 15,
    [string[]]$DocIds = @()
)
$ErrorActionPreference = 'Stop'

$here = (Get-Location).Path
[Environment]::CurrentDirectory = $here
$exe = Join-Path $here 'bin\Debug\MetasonicDocumentUploadPoC.exe'
if (-not (Test-Path $exe)) { throw "Not found: $exe (run from the DocumentUploadPoC folder)" }

Add-Type -AssemblyName System.ServiceModel
$asm = [Reflection.Assembly]::LoadFrom($exe)
$flags = [Reflection.BindingFlags]'Static,Public,NonPublic'
$envType = $asm.GetType('MetasonicDocumentUploadPoC.DmsEnvironment')
$helper = $asm.GetType('MetasonicDocumentUploadPoC.MetasonicInspectHelper')

$envType.GetMethod('ConfigureTls', $flags).Invoke($null, @()) | Out-Null
$envType.GetMethod('LoadDotEnvIfPresent', $flags).Invoke($null, @()) | Out-Null

$client = $helper.GetMethod('CreateClient', $flags).Invoke($null, @(
    [System.ServiceModel.BasicHttpSecurityMode]::None,
    [System.ServiceModel.HttpClientCredentialType]::None,
    $null, $null, $null))
$ld = $helper.GetMethod('Authenticate', $flags).Invoke($null, @($client))
Write-Host ("Logged in as '" + $ld.Username + "' (DB " + $ld.LoginDatabaseName + ")")

function Show-Mails([string]$title, $mails) {
    $list = @($mails)
    Write-Host ""
    Write-Host ("=== " + $title + ": " + $list.Count + " mail(s), showing up to " + $Max + " ===")
    $wf = @($list | Where-Object { $_.IsWorkflowMail })
    Write-Host ("Workflow mails: " + $wf.Count)
    $list | Group-Object WorkflowName | Sort-Object Count -Descending | ForEach-Object {
        Write-Host ("  WorkflowName='" + $_.Name + "' count=" + $_.Count)
    }
    $list | Group-Object StationOrRecipient | Sort-Object Count -Descending | Select-Object -First 10 | ForEach-Object {
        Write-Host ("  Station/Recipient='" + $_.Name + "' count=" + $_.Count)
    }
    $i = 0
    foreach ($m in $list) {
        if ($i -ge $Max) { break }
        $i++
        Write-Host "----"
        Write-Host ("Subject : " + $m.Subject)
        Write-Host ("Sent    : " + $m.SendDate + " | Sender: " + $m.SenderName + " -> " + $m.RecipientName)
        Write-Host ("Workflow: " + $m.IsWorkflowMail + " | Name='" + $m.WorkflowName + "' | Station='" + $m.StationOrRecipient + "' | WfID=" + $m.WorkflowID + " | Proc=" + $m.WorkflowProcID + " | Task=" + $m.WorkflowTaskID + " | External=" + $m.UseExternalWorkFlow + " | Done=" + $m.WorkflowDone + " " + $m.DoneDate)
        if ($m.WorkflowStamps) {
            Write-Host ("Stamps  : " + (($m.WorkflowStamps | ForEach-Object { $_.ID + '=' + $_.StampName }) -join ' | '))
        }
        if ($m.WorkflowHistory) {
            foreach ($h in $m.WorkflowHistory) {
                Write-Host ("  hist  : " + $h.Date + " | " + $h.Name + " | " + $h.User + " | " + $h.Action + " | " + $h.Note)
            }
        }
    }
}

Show-Mails 'Inbox'  ($client.GetInboxMails([ref]$ld, $false))
Show-Mails 'Outbox' ($client.GetOutboxMails([ref]$ld, $false))

foreach ($d in $DocIds) {
    if ([string]::IsNullOrWhiteSpace($d)) { continue }
    $state = $client.GetWorkflowState([ref]$ld, $d.Trim())
    Write-Host ("GetWorkflowState(" + $d + ") = " + $state)
}

try { $client.Close() } catch { $client.Abort() }
