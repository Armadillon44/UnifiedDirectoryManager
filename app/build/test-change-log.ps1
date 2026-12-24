<#
.SYNOPSIS
  Behavioural tests for "Save a log of these changes": the checkbox on the save dialogs, and the log a save writes.

.DESCRIPTION
  A save can now leave a text record of every change, the value it replaced and whether it went in. This suite
  makes real saves through the real edit pane and cloud pane against in-memory stand-ins, reads back the files
  they write, and renders the two dialogs that carry the checkbox.

  What it is mostly about is honesty: the "before" value is the one that was loaded even when the edit replaced
  it in place, a refused change is never listed as made, a save that stopped halfway still leaves its log, and
  the value of a password-type attribute never reaches the file.

  Every log goes to a temporary folder that is deleted afterwards. Nothing here touches the operator's own logs
  or settings.

  STA because view models need a dispatcher and the dialogs are rendered.

  Run with:  pwsh -NoProfile -STA -File ./app/build/test-change-log.ps1
#>
[CmdletBinding()]
param()

Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$debug = Join-Path (Split-Path -Parent $root) 'debug'
foreach ($a in 'UnifiedDirectoryManager.dll', 'UnifiedDirectoryManager.TestSupport.dll') {
    $path = Join-Path $debug $a
    if (-not (Test-Path $path)) { throw "Build first — could not find $path" }
    [System.Reflection.Assembly]::LoadFrom($path) | Out-Null
}
[System.Threading.SynchronizationContext]::SetSynchronizationContext(
    [System.Windows.Threading.DispatcherSynchronizationContext]::new(
        [System.Windows.Threading.Dispatcher]::CurrentDispatcher))

$pass = 0; $fail = 0
function Check([string]$name, $expected, $actual) {
    if ($expected -eq $actual) { $script:pass++; Write-Host "  PASS  $name" -ForegroundColor Green }
    else {
        $script:fail++
        Write-Host "  FAIL  $name" -ForegroundColor Red
        Write-Host "          expected: [$expected]"
        Write-Host "          actual:   [$actual]"
    }
}
function Pump {
    $frame = New-Object System.Windows.Threading.DispatcherFrame
    [System.Windows.Threading.Dispatcher]::CurrentDispatcher.BeginInvoke(
        [System.Windows.Threading.DispatcherPriority]::ApplicationIdle,
        [System.Action] { $frame.Continue = $false }) | Out-Null
    [System.Windows.Threading.Dispatcher]::PushFrame($frame)
}
# A broken build must FAIL a named check, not crash before the tally.
function Safe([scriptblock]$block) { try { & $block } catch { "<error: $($_.Exception.Message)>" } }
function Run($task) {
    $n = 0; while (-not $task.IsCompleted -and $n -lt 200) { Pump; $n++ }
    if (-not $task.IsCompleted) { return '<still running>' }
    try { return $task.GetAwaiter().GetResult() } catch { return "<threw: $($_.Exception.InnerException.Message ?? $_.Exception.Message)>" }
}
function List([object[]]$items) { $l = New-Object System.Collections.ArrayList; foreach ($i in $items) { [void]$l.Add($i) }; return ,$l }
# The log as one string with its line breaks flattened to " | ", so a wildcard can span a value and the next line
# while a check still reads like the file. Typographic marks become plain ASCII: PowerShell treats some as quotes.
function Flat([string]$text) { (($text -split "`r?`n" | ForEach-Object { $_.Trim() }) -join ' | ') -replace '—', '-' -replace '→', '->' -replace '✗', 'X' }
function Log([string]$path) { if (Test-Path -LiteralPath $path) { Flat (Get-Content -Raw -LiteralPath $path) } else { '<no file>' } }

# The doubles this suite needs beyond the shared ones: a dialog that notes how much had been written when the
# file prompt came up, and a Graph that knows one user and accepts or refuses group changes.
Add-Type -ReferencedAssemblies @((Join-Path $debug 'UnifiedDirectoryManager.dll'), (Join-Path $debug 'UnifiedDirectoryManager.TestSupport.dll'),
    'System.Collections', 'System.Runtime', 'netstandard', 'System.Threading.Tasks', 'System.Linq') @'
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnifiedDirectoryManager.Models;
using UnifiedDirectoryManager.Services;
using UnifiedDirectoryManager.TestSupport;
public class LogDialogs : InertDialogService {
    public FakeDirectoryService Watch;
    public int WritesWhenAsked = -1;
    public override string PromptSaveFile(string filter, string defaultFileName, string initialDirectory = null) {
        if (Watch != null) WritesWhenAsked = Watch.Writes.Count;
        return base.PromptSaveFile(filter, defaultFileName, initialDirectory);
    }
    public List<BulkResult> BulkResults = new List<BulkResult>();
    public override void ShowBulkResult(BulkResult result) { BulkResults.Add(result); }
}
public static class BulkHook {
    // The real service, not connected: every write fails, which is enough to see that the hook runs before each one.
    public static List<string> Seen = new List<string>();
    public static async Task<string> Run(DirectoryService service, AdObjectRow[] rows) {
        var changes = new[] { new PendingChange { Op = ChangeOp.Enable } };
        var r = await service.BulkApplyAsync(rows, changes, null, default, row => { Seen.Add(row.Name); return Task.CompletedTask; });
        return string.Join(",", Seen) + "|" + r.FailureCount;
    }
}
public class LogGraph : InertGraphService {
    public bool HasUser = true;
    public HashSet<string> RefuseGroups = new HashSet<string>();
    public string FailUpdate;
    public List<string> Updates = new List<string>();
    public override Task<CloudUserNaming> GetUserNamingByOnPremSidAsync(string sid, CancellationToken ct = default) =>
        Task.FromResult(HasUser ? new CloudUserNaming("cloud-1", "Jane Doe", "jane.doe@contoso.com", null, new string[0], true, sid) : null);
    public override Task<CloudUserInfo> GetUserByUpnAsync(string upn, CancellationToken ct = default) => Task.FromResult<CloudUserInfo>(null);
    public override Task AddMemberToGroupAsync(string g, string m, CancellationToken ct = default) =>
        RefuseGroups.Contains(g) ? Task.FromException(new InvalidOperationException("Graph refused " + g)) : Task.CompletedTask;
    public override Task RemoveMemberFromGroupAsync(string g, string m, CancellationToken ct = default) => AddMemberToGroupAsync(g, m, ct);
    public override Task UpdateUserAsync(string id, IReadOnlyDictionary<string, string> changes, CancellationToken ct = default) {
        if (FailUpdate != null) return Task.FromException(new InvalidOperationException(FailUpdate));
        Updates.Add(id); return Task.CompletedTask;
    }
}
public class LogExchange : InertExchangeService {
    public string[] Unchanged = new string[0];
    public string Fail;
    public override Task<IReadOnlyList<string>> SetDistributionGroupPropertiesAsync(string identity, IReadOnlyList<CloudProperty> changes, CancellationToken ct = default) =>
        Fail != null ? Task.FromException<IReadOnlyList<string>>(new InvalidOperationException(Fail)) : Task.FromResult<IReadOnlyList<string>>(Unchanged);
}
'@

$Fake = [UnifiedDirectoryManager.TestSupport.FakeDirectoryService]
$M = 'UnifiedDirectoryManager.Models'
$User = [UnifiedDirectoryManager.Models.AdObjectType]::User
$Group = [UnifiedDirectoryManager.Models.AdObjectType]::Group
$Channel = [UnifiedDirectoryManager.Models.GroupChannel]
$DOM = 'DC=contoso,DC=net'
$JANE = "CN=Jane Doe,OU=Staff,$DOM"; $TEAM = "CN=Team,OU=Groups,$DOM"
$SALES = "CN=Sales,OU=Groups,$DOM"; $STAFF = "CN=All Staff,OU=Groups,$DOM"; $MKTG = "CN=Marketing,OU=Groups,$DOM"
$BOSS = "CN=Pat Boss,OU=Staff,$DOM"; $NEWBOSS = "CN=Sam Lee,OU=Staff,$DOM"; $BOB = "CN=Bob Roe,OU=Staff,$DOM"
function Multi([string]$ldap, [string]$friendly, [string[]]$values) {
    $a = [UnifiedDirectoryManager.Models.AdAttribute]::new()
    $T = $a.GetType()
    $T.GetProperty('LdapName').SetValue($a, $ldap); $T.GetProperty('FriendlyName').SetValue($a, $friendly)
    $T.GetProperty('IsMultiValued').SetValue($a, $true)
    foreach ($v in $values) { $a.RawValues.Add($v); $a.DisplayValues.Add($v) }
    return $a
}

$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ("udm-changelog-test-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
$logN = 0
function NewLogPath { $script:logN++; Join-Path $tmp "folder$logN\log$logN.log" }   # a folder that does not exist yet

function NewPane([bool]$log = $true) {
    $fake = New-Object UnifiedDirectoryManager.TestSupport.FakeDirectoryService
    $expires = [DateTime]::new(2027, 3, 31, 17, 0, 0, [DateTimeKind]::Local).ToFileTimeUtc().ToString()
    $fake.Objects[$JANE] = [UnifiedDirectoryManager.Models.AdAttribute[]]@(
        $Fake::Attr('displayName', 'Jane Doe'), $Fake::Attr('title', 'Buyer'), $Fake::Attr('department', 'Merchandising'),
        $Fake::Attr('physicalDeliveryOfficeName', 'HQ'), $Fake::Attr('manager', $BOSS), $Fake::Attr('accountExpires', $expires),
        (Multi 'proxyAddresses' 'Proxy addresses' @('SMTP:jane.doe@contoso.com', 'smtp:jd@contoso.com')),
        $Fake::Attr('ms-Mcs-AdmPwd', 'old-S3cret'), $Fake::Attr('userPrincipalName', 'jane.doe@contoso.com'), $Fake::Attr('objectSid', 'S-1-5-21-1-2-3-1001'),
        (Multi 'memberOf' 'Member of' @($SALES, $STAFF)))
    $fake.Objects[$TEAM] = [UnifiedDirectoryManager.Models.AdAttribute[]]@($Fake::Attr('displayName', 'Team'), $Fake::Attr('groupType', '-2147483646'))
    $fake.GroupMembers[$TEAM] = [UnifiedDirectoryManager.Services.GroupMember[]]@([UnifiedDirectoryManager.Services.GroupMember]::new('Bob Roe', $BOB))
    $cs = [System.Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([UnifiedDirectoryManager.Services.ConnectionState])
    $cs.GetType().GetProperty('Username').SetValue($cs, 'CONTOSO\admin'); $fake.Current = $cs
    $dlg = New-Object LogDialogs; $dlg.Watch = $fake; $dlg.RecordAlerts = $true; $dlg.SaveLogAnswer = $log
    $path = NewLogPath; $dlg.SaveFilePath = $path; $dlg.OperationLogFolder = 'C:\Standard\Logs'
    $graph = New-Object LogGraph; $graph.SignedInAccount = 'admin@contoso.com'
    $errors = New-Object System.Collections.Generic.List[string]; $saved = New-Object System.Collections.Generic.List[string]
    $vm = [UnifiedDirectoryManager.ViewModels.EditPaneViewModel]::new($fake, $dlg, [Action[string]] ({ param($m) $errors.Add($m) }.GetNewClosure()),
        $graph, (New-Object UnifiedDirectoryManager.TestSupport.InertExchangeService))
    $vm.add_ChangeLogSaved({ param($p) $saved.Add($p) }.GetNewClosure())
    return @{ Vm = $vm; Fake = $fake; Dlg = $dlg; Graph = $graph; Errors = $errors; Saved = $saved; Path = $path }
}
function Field($vm, [string]$ldap) {
    foreach ($c in $vm.General, $vm.Account, $vm.Address, $vm.Organization, $vm.Email) { foreach ($f in $c) { if ($f.LdapName -eq $ldap) { return $f } } }
}
function Attr($vm, [string]$ldap) { @($vm.AllAttributes | Where-Object { $_.LdapName -eq $ldap })[0] }
function Row($vm, [string]$name) { $vm.MemberOf | Where-Object { $_.Name -eq $name } | Select-Object -First 1 }
function Pick([string]$name, [string]$dn) { return ,([UnifiedDirectoryManager.Models.AdObjectRow[]]@((New-Object UnifiedDirectoryManager.Models.AdObjectRow -Property @{ Name = $name; DistinguishedName = $dn }))) }
function Save($t) { [void](Run ($t.Vm.SaveCommand.ExecuteAsync($null))) }
function LoadJane($t) { [void](Run ($t.Vm.LoadAsync($JANE, $User))) }

try {

Write-Host "`n--- asking for a log ---"
$t = NewPane $false; LoadJane $t
(Field $t.Vm 'title').EditText = 'Senior Buyer'
Save $t
Check 'the save confirmation offers the log'             1 $t.Dlg.SaveConfirmations
Check '  unticked, no file is asked for'                  0 $t.Dlg.SaveFilePrompts.Count
Check '  the change is saved'                             1 $t.Fake.Writes.Count
Check '  and nothing is written to disk'                  $false (Test-Path -LiteralPath $t.Path)
$t = NewPane; LoadJane $t
(Field $t.Vm 'title').EditText = 'Senior Buyer'
Save $t
Check 'ticked, the file dialog opens once'                1 $t.Dlg.SaveFilePrompts.Count
Check '  before anything is written'                      0 $t.Dlg.WritesWhenAsked
Check '  on the standard log folder'                      'C:\Standard\Logs' (Safe { $t.Dlg.SaveFilePrompts[0].Item3 })
Check '  with a name that says what and when'             $true ((Safe { $t.Dlg.SaveFilePrompts[0].Item2 }) -match '^changes-Jane Doe-\d{8}-\d{6}\.log$')
Check '  the change is saved'                             1 $t.Fake.Writes.Count
Check '  the log is where it was asked for'               $true (Test-Path -LiteralPath $t.Path)
Check '  and the window is told where'                    $t.Path (Safe { $t.Saved[0] })

Write-Host "`n--- what the log says ---"
$text = Log $t.Path
Check 'it names the object'                               $true ($text -like "*Object   : Jane Doe (User) | $JANE*")
Check '  who saved it'                                    $true ($text -like '*Saved by : CONTOSO\admin (Active Directory)*')
Check '  not the cloud account, which did nothing'        $false ($text -like '*admin@contoso.com*')
Check '  and when'                                        $true ($text -match 'Saved at : \d{4}-\d\d-\d\d \d\d:\d\d:\d\d')
Check 'a change gives the attribute, before and after'    $true ($text -like '*1. Changed Job title (title) | Before : Buyer | After  : Senior Buyer*')
Check '  and the summary counts it'                       $true ($text -like '*Summary  : 1 succeeded, 0 failed.*')

$t = NewPane; LoadJane $t
$proxies = Attr $t.Vm 'proxyAddresses'
# The multi-value editor replaces the values in place, as EditAttribute does.
$proxies.RawValues.Clear(); $proxies.DisplayValues.Clear()
foreach ($v in 'SMTP:jane.smith@contoso.com', 'smtp:jane.doe@contoso.com', 'smtp:jd@contoso.com') { $proxies.RawValues.Add($v); $proxies.DisplayValues.Add($v) }
$proxies.MultiValueEdited = $true
(Field $t.Vm 'physicalDeliveryOfficeName').EditText = ''
(Field $t.Vm 'streetAddress').EditText = "1 Main St`r`nSuite 2"
$t.Dlg.PickedObjects = Pick 'Sam Lee' $NEWBOSS
$t.Vm.PickManagerCommand.Execute($null)
$t.Vm.AccountNeverExpires = $true
$t.Vm.PasswordNeverExpires = $true
$t.Vm.IsProtectedFromDeletion = $true
(Attr $t.Vm 'ms-Mcs-AdmPwd').EditText = 'new-S3cret'
Save $t
$text = Log $t.Path
Check 'a list gives every value, before and after'        $true ($text -like '*Changed Proxy addresses (proxyAddresses) | Before : SMTP:jane.doe@contoso.com | smtp:jd@contoso.com | After  : SMTP:jane.smith@contoso.com | smtp:jane.doe@contoso.com | smtp:jd@contoso.com*')
Check 'a cleared value says what it was'                  $true ($text -like '*Cleared Office (physicalDeliveryOfficeName) | Before : HQ | After  : (not set)*')
Check 'a value set for the first time says so'            $true ($text -like '*Set Street (streetAddress) | Before : (not set) | After  : 1 Main St | Suite 2*')
Check 'a manager is named, with the DN to put it back'    $true ($text -like "*Changed Manager | Before : Pat Boss  -  $BOSS | After  : Sam Lee  -  $NEWBOSS*")
Check 'an expiry is a date, not a number'                 $true ($text -like '*Account expires (accountExpires) | Before : 2027-03-31 17:00 | After  : Never*')
Check 'a password option is on or off'                    $true ($text -like '*Changed Password never expires | Before : off | After  : on*')
Check 'and so is deletion protection'                     $true ($text -like '*Changed Protect from accidental deletion | Before : off | After  : on*')
Check 'a password-type value is withheld'                 $true ($text -like '*(ms-Mcs-AdmPwd) | Before : (not recorded) | After  : (not recorded)*')
Check '  old and new both'                                'False|True' "$($text -like '*S3cret*')|$($text -like '*Summary*')"

$t = NewPane; [void](Run ($t.Vm.LoadAsync($TEAM, $Group)))
$t.Vm.GroupScope = [UnifiedDirectoryManager.Services.GroupScope]::Universal
$t.Dlg.PickedObjects = Pick 'Jane Doe' $JANE
$t.Vm.AddMembersCommand.Execute($null)
$t.Vm.RemoveMemberCommand.Execute((List @($t.Vm.Members | Where-Object { $_.Name -eq 'Bob Roe' })))
Save $t
$text = Log $t.Path
Check 'a group is recorded as a group'                    $true ($text -like '*Object   : Team (Group)*')
Check '  its type in words'                               $true ($text -match 'Before : Security . Global \| After  : Security . Universal')
Check '  members added, by name and DN'                   $true ($text -like "*=== Members === | *Added 1 member | * Jane Doe  -  $JANE*")
Check '  and members removed'                             $true ($text -like "*Removed 1 member | * Bob Roe  -  $BOB*")

Write-Host "`n--- memberships ---"
$t = NewPane; LoadJane $t
$t.Vm.RemoveFromGroupCommand.Execute((List @((Row $t.Vm $SALES), (Row $t.Vm $STAFF))))
$t.Dlg.PickedGroups = [UnifiedDirectoryManager.Models.GroupRef[]]@(
    [UnifiedDirectoryManager.Models.GroupRef]::new($Channel::OnPremAd, 'Marketing', $MKTG, $null, $null, ''),
    [UnifiedDirectoryManager.Models.GroupRef]::new($Channel::EntraGraph, 'Cloud Team', $null, 'grp-1', $null, ''),
    [UnifiedDirectoryManager.Models.GroupRef]::new($Channel::EntraGraph, 'Closed Team', $null, 'grp-2', $null, ''))
$t.Vm.AddToGroupsCommand.Execute($null)
[void]$t.Fake.FailWritesFor.Add($STAFF); [void]$t.Graph.RefuseGroups.Add('grp-2')
$t.Dlg.PickedObjects = Pick 'Bob Roe' $BOB
$t.Vm.AddDirectReportsCommand.Execute($null)
Save $t
$text = Log $t.Path
Check 'an added group is recorded with its DN'            $true ($text -like "*Added to group Marketing (On-prem) | $MKTG*")
Check '  a removed one too'                               $true ($text -like "*Removed from group * (On-prem) | $SALES*")
Check '  a cloud group with its object ID'                $true ($text -like '*Added to group Cloud Team (Cloud) | Object ID grp-1*')
Check 'a refused group is a failure, with the reason'     $true ($text -like "*X FAILED - Remove from group * (On-prem) | $STAFF | Reason : the directory refused $STAFF*")
Check '  and is not also listed as made'                  $false ($text -match ('Removed from group [^|]*\| ' + [regex]::Escape($STAFF)))
Check '  a refused cloud group likewise'                  $true ($text -like '*X FAILED - Add to group Closed Team (Cloud) | Object ID grp-2 | Reason : *Graph refused grp-2*')
Check 'a direct report says what it did to them'          $true ($text -like "*Added direct report Bob Roe | $BOB | Their manager is now Jane Doe.*")
Check 'the summary counts both kinds'                     $true ($text -like '*Summary  : 4 succeeded, 2 failed.*')
Check 'and both accounts are named'                       $true ($text -like '*Saved by : CONTOSO\admin (Active Directory) | admin@contoso.com (Microsoft 365)*')
$t = NewPane; $t.Graph.HasUser = $false; LoadJane $t
$t.Dlg.PickedGroups = [UnifiedDirectoryManager.Models.GroupRef[]]@([UnifiedDirectoryManager.Models.GroupRef]::new($Channel::EntraGraph, 'Cloud Team', $null, 'grp-1', $null, ''))
$t.Vm.AddToGroupsCommand.Execute($null)
Save $t
Check 'a user not in Entra: the group is not claimed'     $true ((Log $t.Path) -like '*X FAILED - Add to group Cloud Team (Cloud)*Reason : Couldn''t find this object in Entra ID*Summary  : 0 succeeded, 1 failed.*')
Check '  and the operator still hears about it once'      1 $t.Errors.Count

Write-Host "`n--- a save that stops halfway ---"
$t = NewPane; LoadJane $t
(Field $t.Vm 'title').EditText = 'Senior Buyer'; (Field $t.Vm 'department').EditText = 'Buying'
$t.Vm.RemoveFromGroupCommand.Execute((List @(Row $t.Vm $SALES)))
[void]$t.Fake.FailWritesFor.Add($JANE)
Save $t
$text = Log $t.Path
Check 'a refused property write still leaves a log'       $true ($text -like "*X FAILED - 2 property changes, sent together | Reason : the directory refused $JANE*")
Check '  listing what was tried'                          $true ($text -like '*Job title (title): Buyer  ->  Senior Buyer*Department: Merchandising  ->  Buying*')
Check '  not claiming none of it was written'             $true ($text -like '*Not confirmed as written. Reload the object*')
Check '  nor that any of it was'                          $false ($text -like '*Changed Job title*')
Check '  and what was never tried'                        $true ($text -like '*NOT ATTEMPTED - Remove from group: *')
Check '  in the summary too'                              $true ($text -like '*Summary  : 0 succeeded, 1 failed, 1 not attempted.*')

Write-Host "`n--- changing your mind, and when the log cannot be saved ---"
$t = NewPane; LoadJane $t
(Field $t.Vm 'title').EditText = 'Senior Buyer'
$t.Dlg.SaveFilePath = $null; $t.Dlg.NextConfirmAnswers.Enqueue($true); $t.Dlg.NextConfirmAnswers.Enqueue($false)
Save $t
Check 'no location chosen: it asks before going on'       $true ((Safe { $t.Dlg.Confirmations[1].Item2 }) -like '*without a log*')
Check '  No writes nothing'                               0 $t.Fake.Writes.Count
Check '  and keeps the edit'                              'Senior Buyer' (Field $t.Vm 'title').EditText
$t.Dlg.NextConfirmAnswers.Enqueue($true); $t.Dlg.NextConfirmAnswers.Enqueue($true)
Save $t
Check '  Yes saves without one'                           '1|0' "$($t.Fake.Writes.Count)|$($t.Saved.Count)"
$t = NewPane; LoadJane $t
(Field $t.Vm 'title').EditText = 'Senior Buyer'
$t.Dlg.ConfirmAnswer = $false
Save $t
Check 'cancelling the save asks for no file'              '0|0' "$($t.Dlg.SaveFilePrompts.Count)|$($t.Fake.Writes.Count)"
$t = NewPane; LoadJane $t
(Field $t.Vm 'title').EditText = 'Senior Buyer'
$t.Dlg.SaveFilePath = $tmp   # a folder: writing a file there fails
Save $t
Check 'a log that cannot be written is reported'          $true ((Safe { $t.Dlg.Alerts[0].Item2 }) -like '*couldn''t be saved*does not affect the changes*')
Check '  and does not fail the save'                      '1|0|False' "$($t.Fake.Writes.Count)|$($t.Errors.Count)|$($t.Vm.HasUnsavedChanges())"

Write-Host "`n--- the unsaved-changes prompt ---"
$t = NewPane; LoadJane $t
(Field $t.Vm 'title').EditText = 'Senior Buyer'
$t.Dlg.UnsavedAnswer = [UnifiedDirectoryManager.Services.UnsavedChoice]::SaveWithLog
Check 'saving from the prompt with a log goes ahead'      $true (Run ($t.Vm.ConfirmLeaveAsync()))
Check '  without asking to confirm again'                 0 $t.Dlg.Confirmations.Count
Check '  and writes the log'                              $true ((Log $t.Path) -like '*Changed Job title (title) | Before : Buyer*')
$t = NewPane; LoadJane $t
(Field $t.Vm 'title').EditText = 'Senior Buyer'
$t.Dlg.UnsavedAnswer = [UnifiedDirectoryManager.Services.UnsavedChoice]::Save
[void](Run ($t.Vm.ConfirmLeaveAsync()))
Check 'saving from it without one writes no log'          '1|0' "$($t.Fake.Writes.Count)|$($t.Dlg.SaveFilePrompts.Count)"
$t = NewPane; LoadJane $t
(Field $t.Vm 'title').EditText = 'Senior Buyer'
$t.Dlg.UnsavedAnswer = [UnifiedDirectoryManager.Services.UnsavedChoice]::SaveWithLog
$t.Dlg.SaveFilePath = $null; $t.Dlg.ConfirmAnswer = $false
Check 'backing out of the file dialog stays put'          $false (Run ($t.Vm.ConfirmLeaveAsync()))
Check '  with nothing written'                            0 $t.Fake.Writes.Count

Write-Host "`n--- the cloud pane ---"
$RowT = [UnifiedDirectoryManager.Models.CloudObjectRow]; $K = [UnifiedDirectoryManager.Models.CloudObjectKind]
$Prop = [UnifiedDirectoryManager.Models.CloudProperty]; $Ed = [UnifiedDirectoryManager.Models.CloudPropertyEditability]::Editable
$Editor = [UnifiedDirectoryManager.Models.CloudPropertyEditor]
function CloudPane($kind, $source) {
    $dlg = New-Object LogDialogs; $dlg.RecordAlerts = $true; $dlg.SaveLogAnswer = $true; $path = NewLogPath; $dlg.SaveFilePath = $path
    $graph = New-Object LogGraph; $graph.SignedInAccount = 'admin@contoso.com'; $ex = New-Object LogExchange
    $vm = [UnifiedDirectoryManager.ViewModels.CloudObjectDetailViewModel]::new($graph, $ex, $dlg)
    $r = $RowT::new()
    $RowT.GetProperty('Id').SetValue($r, 'obj-1'); $RowT.GetProperty('DisplayName').SetValue($r, 'Jane Cloud'); $RowT.GetProperty('Kind').SetValue($r, $kind)
    if ($null -ne $source) { $RowT.GetProperty('Source').SetValue($r, $source) }
    $r.Values['userPrincipalName'] = 'jane.cloud@contoso.com'; $r.Values['primarySmtpAddress'] = 'all@contoso.com'
    $vm.SetTarget($r); for ($i = 0; $i -lt 10; $i++) { Pump }
    $title = $Prop::new('jobTitle', 'Job title', 'Buyer', $Ed, $null, $Editor::Text, $null, $null)
    $office = $Prop::new('officeLocation', 'Office', '', $Ed, $null, $Editor::Text, $null, $null)
    $owners = $Prop::new('managedBy', 'Owners', 'Pat', $Ed, $null, $Editor::Recipients, $null, $null)
    $owners.SetRecipientBaseline([string[]]@('pat@contoso.com'))
    $vm.Sections.Clear()
    $props = [System.Collections.Generic.List[UnifiedDirectoryManager.Models.CloudProperty]]::new(); $props.Add($title); $props.Add($office); $props.Add($owners)
    $vm.Sections.Add([UnifiedDirectoryManager.Models.CloudPropertySection]::new('Test', $props))
    return @{ Vm = $vm; Dlg = $dlg; Graph = $graph; Ex = $ex; Path = $path; Title = $title; Office = $office; Owners = $owners }
}
function SaveCloud($c) { [void](Run ($c.Vm.SaveCommand.ExecuteAsync($null))) }
$c = CloudPane $K::User $null
$c.Title.Value = 'Senior Buyer'; $c.Office.Value = 'HQ'
SaveCloud $c
$text = Log $c.Path
Check 'a cloud save offers the log too'                   1 $c.Dlg.SaveConfirmations
Check '  names the user by address and ID'                $true ($text -like '*Object   : Jane Cloud (Entra ID user) | jane.cloud@contoso.com  -  obj-1*')
Check '  and the cloud account only'                      $true ($text -like '*Saved by : admin@contoso.com (Microsoft 365) | Saved at*')
Check '  with before and after'                           $true ($text -like '*Changed Job title (jobTitle) | Before : Buyer | After  : Senior Buyer*Set Office (officeLocation) | Before : (not set) | After  : HQ*')
Check '  and the pane says where it went'                 $true ($c.Vm.Status -like "Saved 2 change(s). Log saved to $($c.Path)*")
$c = CloudPane $K::User $null; $c.Graph.FailUpdate = 'Insufficient privileges'
$c.Title.Value = 'Senior Buyer'
SaveCloud $c
Check 'a refused cloud save is logged as refused'         $true ((Log $c.Path) -like '*X FAILED - 1 property change | Reason : Insufficient privileges*Summary  : 0 succeeded, 1 failed.*')
Check '  and not as made'                                 $false ((Log $c.Path) -like '*Changed Job title*')
$c = CloudPane $K::Group ([UnifiedDirectoryManager.Models.CloudObjectSource]::Exchange); $c.Ex.Unchanged = [string[]]@('jobTitle')
$c.Title.Value = 'buyer'
$c.Owners.SetRecipients([string[]]@('pat@contoso.com', 'sam@contoso.com'), 'Pat, Sam')
SaveCloud $c
$text = Log $c.Path
Check 'an Exchange save records recipients by address'    $true ($text -like '*Changed Owners (managedBy) | Before : pat@contoso.com | After  : pat@contoso.com | sam@contoso.com*')
Check '  and says what already matched'                   $true ($text -like '*No change needed: Job title (jobTitle) | Value  : buyer*')
$c = CloudPane $K::User $null; $c.Dlg.SaveLogAnswer = $false; $c.Title.Value = 'Senior Buyer'
SaveCloud $c
Check 'unticked, a cloud save writes no log'              '1|0|False' "$($c.Graph.Updates.Count)|$($c.Dlg.SaveFilePrompts.Count)|$(Test-Path -LiteralPath $c.Path)"
$c = CloudPane $K::User $null; $c.Title.Value = 'Senior Buyer'; $c.Dlg.SaveFilePath = $null
$c.Dlg.NextConfirmAnswers.Enqueue($true); $c.Dlg.NextConfirmAnswers.Enqueue($false)
SaveCloud $c
Check 'backing out of a cloud save writes nothing'        0 $c.Graph.Updates.Count

Write-Host "`n--- bulk edit ---"
$Set = [UnifiedDirectoryManager.Models.ChangeOp]::Set
$ANN = "CN=Ann Poe,OU=Staff,$DOM"; $BEN = "CN=Ben Fox,OU=Staff,$DOM"; $CAL = "CN=Cal Ray,OU=Staff,$DOM"
function Person([string]$name, [string]$dn) {
    $r = New-Object UnifiedDirectoryManager.Models.AdObjectRow -Property @{ Name = $name; DistinguishedName = $dn }
    $r.GetType().GetProperty('Type').SetValue($r, $User); return $r
}
function NewBulk([string[]]$who = @('Ann', 'Ben', 'Cal')) {
    $fake = New-Object UnifiedDirectoryManager.TestSupport.FakeDirectoryService
    $fake.Objects[$ANN] = [UnifiedDirectoryManager.Models.AdAttribute[]]@($Fake::Attr('title', 'Buyer'), $Fake::Attr('company', 'LaCrosse'), $Fake::Attr('userAccountControl', '512'), (Multi 'memberOf' 'Member of' @($SALES)))
    $fake.Objects[$BEN] = [UnifiedDirectoryManager.Models.AdAttribute[]]@($Fake::Attr('title', 'Analyst'), $Fake::Attr('userAccountControl', '66050'))
    $fake.Objects[$CAL] = [UnifiedDirectoryManager.Models.AdAttribute[]]@($Fake::Attr('company', 'Danner'), $Fake::Attr('userAccountControl', '512'))
    $cs = [System.Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([UnifiedDirectoryManager.Services.ConnectionState])
    $cs.GetType().GetProperty('Username').SetValue($cs, 'CONTOSO\admin'); $fake.Current = $cs
    $dlg = New-Object LogDialogs; $dlg.Watch = $fake; $dlg.RecordAlerts = $true; $dlg.SaveLogAnswer = $true
    $path = NewLogPath; $dlg.SaveFilePath = $path; $dlg.OperationLogFolder = 'C:\Standard\Logs'
    $all = @{ Ann = (Person 'Ann Poe' $ANN); Ben = (Person 'Ben Fox' $BEN); Cal = (Person 'Cal Ray' $CAL) }
    $rows = [UnifiedDirectoryManager.Models.AdObjectRow[]]@($who | ForEach-Object { $all[$_] })
    $vm = [UnifiedDirectoryManager.ViewModels.BulkEditViewModel]::new($fake, $dlg, $rows)
    return @{ Vm = $vm; Fake = $fake; Dlg = $dlg; Path = $path }
}
function Queue($b, [string]$ldap, [string]$value) {
    $b.Vm.SelectedAttribute = @($b.Vm.Attributes | Where-Object { $_.LdapName -eq $ldap })[0]; $b.Vm.AttributeValue = $value
    $b.Vm.AddSetChangeCommand.Execute($null)
}
function Groups($b, [bool]$add, [string]$name, [string]$dn) {
    $b.Dlg.PickedObjects = Pick $name $dn
    if ($add) { $b.Vm.AddGroupsCommand.Execute($null) } else { $b.Vm.RemoveGroupsCommand.Execute($null) }
}
function Apply($b) { [void](Run ($b.Vm.ApplyCommand.ExecuteAsync($null))) }
# One object's block of the log, so a check cannot be satisfied by somebody else's.
function Block([string]$text, [string]$name) { ([regex]::Match($text, "=== User: $name ===.*?(?==== |-{20}|$)")).Value }

$b = NewBulk
Queue $b 'title' 'Buyer'; Queue $b 'company' ''; Groups $b $true 'Sales' $SALES; Groups $b $false 'Marketing' $MKTG
$b.Vm.AddDisableCommand.Execute($null)
[void]$b.Fake.FailWritesFor.Add($CAL)
Apply $b
$text = Log $b.Path
Check 'a bulk edit offers the log'                        1 $b.Dlg.SaveConfirmations
Check '  the file dialog opens before anything is written' 0 $b.Dlg.WritesWhenAsked
Check '  on the standard folder, named for the bulk edit' $true ((Safe { "$($b.Dlg.SaveFilePrompts[0].Item3)|$($b.Dlg.SaveFilePrompts[0].Item2)" }) -match '^C:\\Standard\\Logs\|bulk-edit-3 objects-\d{8}-\d{6}\.log$')
Check 'it reads each object just before writing it'       "$ANN@0;$BEN@1;$CAL@2" (@($b.Fake.AttributeReads | ForEach-Object { "$($_.Item1)@$($_.Item3)" }) -join ';')
Check '  and only what is being changed'                  'company,memberOf,title,userAccountControl' (Safe { (@($b.Fake.AttributeReads[0].Item2) | Sort-Object) -join ',' })
Check 'the log lists the changes once, at the top'        $true ($text -like '*Objects  : 3 | Changes  : Set Job title (title) to Buyer | Clear Company | Add to group Sales | Remove from group Marketing | Disable account | Saved by : CONTOSO\admin (Active Directory)*')
$annLog = Block $text 'Ann Poe'; $benLog = Block $text 'Ben Fox'; $calLog = Block $text 'Cal Ray'
Check 'each object has its own block, numbered from 1'    $true (($annLog -like "*=== User: Ann Poe === | $ANN | 1. *5. *") -and ($benLog -like "*=== User: Ben Fox === | $BEN | 1. *5. *"))
Check '  with the value it had'                           $true ($benLog -like '*Changed Job title (title) | Before : Analyst | After  : Buyer*')
Check '  a value it already had is not called a change'   $true ($annLog -like '*No change needed: Job title (title) | Value  : Buyer*')
Check '  a cleared value says what it was'                $true ($annLog -like '*Cleared Company | Before : LaCrosse | After  : (not set)*')
Check '  one that was never set says so'                  $true ($benLog -like '*No change needed: Company | Value  : (not set)*')
Check '  a group it joined'                               $true ($benLog -like "*Added to group Sales | $SALES*")
Check '  a group it was already in'                       $true ($annLog -like "*No change needed: already in group Sales | $SALES*")
Check '  a group it was not in to begin with'             $true ($annLog -like "*No change needed: was not in group Marketing | $MKTG*")
Check '  an account it disabled'                          $true ($annLog -like '*Changed Account status | Before : Enabled | After  : Disabled*')
Check '  one that was disabled already'                   $true ($benLog -like '*No change needed: Account status | Value  : Disabled*')
Check 'a refused object is a failure, with the reason'    $true ($calLog -like "*1. X FAILED - 5 changes, sent together | Reason : the directory refused $CAL | Not confirmed as written.*")
Check '  listing what was tried on it'                    $true ($calLog -like '*Company: Danner  ->  (not set)*Member of group Sales: no  ->  yes*Account status: Enabled  ->  Disabled*')
Check '  and none of it as made'                          $false ($calLog -match 'Changed|Cleared|Added to')
Check 'the summary counts objects'                        $true ($text -like '*Summary  : 2 of 3 object(s) succeeded, 1 failed.*')
Check 'the window says where the log went'                "Done: 2 succeeded, 1 failed. Log saved to $($b.Path)." $b.Vm.Status
Check '  and still shows the results'                     1 $b.Dlg.BulkResults.Count

$b = NewBulk 'Ben'
Queue $b 'title' 'Buyer'; Queue $b 'title' 'Senior Buyer'
Groups $b $true 'Sales' $SALES; Groups $b $false 'Sales' $SALES
[void]$b.Vm.AddEnableCommand.Execute($null); $b.Vm.AddDisableCommand.Execute($null)
Apply $b
$text = Log $b.Path
Check 'one object: the file is named after it'            $true ((Safe { $b.Dlg.SaveFilePrompts[0].Item2 }) -like 'bulk-edit-Ben Fox-*')
Check 'a second change starts from the first one''s result' $true ($text -like '*Before : Analyst | After  : Buyer*Before : Buyer | After  : Senior Buyer*')
Check '  for groups too'                                  $true ($text -like '*Added to group Sales*Removed from group Sales*')
Check '  and for the account'                             $true ($text -like '*Before : Disabled | After  : Enabled*Before : Enabled | After  : Disabled*')
$b = NewBulk 'Ann'; [void]$b.Fake.FailReadsFor.Add($ANN)
Queue $b 'title' 'Buyer'; Groups $b $true 'Sales' $SALES
Apply $b
$text = Log $b.Path
Check 'an object that cannot be read is still changed'    1 $b.Fake.Writes.Count
Check '  and the log does not guess what it had'          $true ($text -like '*Changed Job title (title) | Before : (could not be read) | After  : Buyer*Added to group Sales*')
$b = NewBulk; $b.Dlg.SaveLogAnswer = $false
Queue $b 'title' 'Buyer'
Apply $b
Check 'unticked, nothing is read first or logged'         '3|0|0|False' "$($b.Fake.Writes.Count)|$($b.Fake.AttributeReads.Count)|$($b.Dlg.SaveFilePrompts.Count)|$(Test-Path -LiteralPath $b.Path)"
Check '  and the status is as it was'                     'Done: 3 succeeded, 0 failed.' $b.Vm.Status
$b = NewBulk; $b.Dlg.SaveFilePath = $null; $b.Dlg.NextConfirmAnswers.Enqueue($true); $b.Dlg.NextConfirmAnswers.Enqueue($false)
Queue $b 'title' 'Buyer'
Apply $b
Check 'backing out of the file dialog changes nobody'     '0|1' "$($b.Fake.Writes.Count)|$($b.Vm.Changes.Count)"
$b = NewBulk; $b.Dlg.SaveFilePath = $tmp
Queue $b 'title' 'Buyer'
Apply $b
Check 'a bulk log that cannot be written is reported'     $true ((Safe { $b.Dlg.Alerts[0].Item2 }) -like '*couldn''t be saved*')
Check '  and the edit still counts as done'               'Done: 3 succeeded, 0 failed.' $b.Vm.Status
Check 'the real service runs the hook before each object' 'Ann Poe,Ben Fox|2' (Run ([BulkHook]::Run((New-Object UnifiedDirectoryManager.Services.DirectoryService), [UnifiedDirectoryManager.Models.AdObjectRow[]]@((Person 'Ann Poe' $ANN), (Person 'Ben Fox' $BEN)))))

Write-Host "`n--- the real dialogs ---"
$app = [UnifiedDirectoryManager.App]::new(); $app.ShutdownMode = 'OnExplicitShutdown'; $app.InitializeComponent()
$V = [System.Windows.Visibility]
$NonPublic = [System.Reflection.BindingFlags]'NonPublic,Instance'
function Show($w) { $w.Left = -4000; $w.WindowStartupLocation = 'Manual'; $w.ShowActivated = $false; $w.Show(); for ($i = 0; $i -lt 5; $i++) { Pump } }
# OnOk/OnSave set DialogResult, which WPF allows only under ShowDialog; the choice is made before that throws.
function Press($w, [string]$handler) { try { $w.GetType().GetMethod($handler, $NonPublic).Invoke($w, @($null, $null)) } catch { } }
$w = [UnifiedDirectoryManager.Views.Dialogs.ConfirmWindow]::new('Confirm changes', 'Apply 1 change?', [string[]]@('Set title'), $true); Show $w
$box = $w.FindName('LogCheck')
Check 'the save confirmation shows the checkbox'          "$($V::Visible)|False" "$($box.Visibility)|$($box.IsChecked)"
Check '  worded as asked'                                 'Save a log of these changes' $box.Content
Check '  off means no log'                                $false $w.SaveLog
$box.IsChecked = $true
Check '  ticked means a log'                              $true $w.SaveLog
$w.Close(); Pump
$w = [UnifiedDirectoryManager.Views.Dialogs.ConfirmWindow]::new('Unlock', 'Unlock account?', [string[]]@('Unlock'), $false); Show $w
Check 'other confirmations do not have it'                $V::Collapsed $w.FindName('LogCheck').Visibility
$w.Close(); Pump
$Choice = [UnifiedDirectoryManager.Services.UnsavedChoice]
$w = [UnifiedDirectoryManager.Views.Dialogs.UnsavedChangesWindow]::new('Unsaved changes', 'Unsaved', [string[]]@('Set title')); Show $w
$box = $w.FindName('LogCheck')
Check 'the unsaved-changes prompt shows it, unticked'     "$($V::Visible)|False" "$($box.Visibility)|$($box.IsChecked)"
Press $w 'OnSave'
Check '  Save on its own is a plain save'                 $Choice::Save $w.Choice
$box.IsChecked = $true; Press $w 'OnSave'
Check '  ticked, it is a save with a log'                 $Choice::SaveWithLog $w.Choice
Press $w 'OnDiscard'
Check '  and Discard is still Discard'                    $Choice::Discard $w.Choice
$w.Close(); Pump

# The bulk window's status now carries a path. It must wrap, not push Apply and Close out of the window.
$b = NewBulk; $b.Vm.Status = 'Done: 3 succeeded, 0 failed. Log saved to ' + ('C:\A long folder name\' * 12) + 'bulk-edit.log.'
$w = [UnifiedDirectoryManager.Views.Dialogs.BulkEditWindow]::new(); $w.DataContext = $b.Vm; Show $w
$close = $w.FindName('CloseButton'); $right = Safe { $close.TranslatePoint([System.Windows.Point]::new($close.ActualWidth, 0), $w.Content).X }
Check 'a long log path leaves the bulk buttons in view'   $true ($close.ActualWidth -ge 90 -and $right -le ($w.Content.ActualWidth + 1))
Check '  and wraps'                                       $true ($w.FindName('StatusText').ActualHeight -gt 30)
$w.Close(); Pump

# The folder the file dialog opens on: the one from Settings, else the standard one.
$ServiceT = [UnifiedDirectoryManager.Views.DialogService]
$service = [System.Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($ServiceT)
$settings = New-Object UnifiedDirectoryManager.Services.AppSettings
$ServiceT.GetField('_settings', $NonPublic).SetValue($service, $settings)
Check 'logs default to the standard folder'               ([UnifiedDirectoryManager.Services.OperationLog]::DefaultDirectory) $service.OperationLogFolder
$settings.OperationLogDirectory = 'D:\Tickets\Logs'
Check '  or to the one set in Settings'                   'D:\Tickets\Logs' $service.OperationLogFolder

}
finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}

Write-Host ""
Write-Host "pass=$pass fail=$fail"
if ($fail -gt 0) { exit 1 }
