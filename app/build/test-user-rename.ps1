<#
.SYNOPSIS
  Behavioural tests for renaming users, for the GUID-backed default manager in templates, and for finding a
  renamed user's cloud copy by SID.

.DESCRIPTION
  A user rename writes in AD only (every name of a synced user is mastered there), but it checks AD, Microsoft 365
  and Exchange Online before it writes. This suite drives the real UserRenameService, the dialog's view model and
  the rendered window against in-memory stand-ins, and asserts on what is WRITTEN: which attributes, with which
  values, in which order, and what the operator is shown afterwards.

  The template and scenario stores are the real ones, pointed at a temporary folder that is deleted afterwards.
  Nothing here touches the operator's own templates, scenarios or settings.

  STA because the view model and the rendered dialog need a dispatcher.

  Run with:  pwsh -NoProfile -STA -File ./app/build/test-user-rename.ps1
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

# Continuations must come back to this thread, as they do in the app; see test-busy-indicator.ps1.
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
# PowerShell's -eq ignores case, so Check cannot tell "SMTP:" from "smtp:", which is the whole difference between
# a primary and an alias. Where case is the point, this compares exactly.
function CheckExact([string]$name, [string]$expected, [string]$actual) {
    if ($expected -ceq $actual) { $script:pass++; Write-Host "  PASS  $name" -ForegroundColor Green }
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
# A broken build must FAIL a named check, not crash before the tally. The parameter is NOT called $s: PowerShell
# scopes dynamically, so a block reading the suite's own $s would see the parameter instead.
function Safe([scriptblock]$block) { try { & $block } catch { "<error: $($_.Exception.Message)>" } }
# Never blocks on an unfinished task: its remainder needs this thread's dispatcher.
function Run($task) {
    $n = 0; while (-not $task.IsCompleted -and $n -lt 200) { Pump; $n++ }
    if (-not $task.IsCompleted) { return '<still running>' }
    try { return $task.GetAwaiter().GetResult() } catch { return "<threw: $($_.Exception.InnerException.Message ?? $_.Exception.Message)>" }
}
function Multi([string]$ldap, [string[]]$values) {
    $a = [UnifiedDirectoryManager.TestSupport.FakeDirectoryService]::Attr($ldap, $values[0])
    for ($i = 1; $i -lt $values.Count; $i++) { $a.RawValues.Add($values[$i]); $a.DisplayValues.Add($values[$i]) }
    return $a
}
function Joined($list) { (@($list) -join ' ') }
$None = [System.Threading.CancellationToken]::None
$Fake = [UnifiedDirectoryManager.TestSupport.FakeDirectoryService]
$Naming = [UnifiedDirectoryManager.Services.UserNaming]
$Origin = [UnifiedDirectoryManager.Models.UserRenameOrigin]
$Models = 'UnifiedDirectoryManager.Models'
function Source($origin, [string]$id) { [UnifiedDirectoryManager.Models.UserRenameSource]::new($origin, $id, $null) }
# Names only unless a logon name is given.
function Request([string]$first, [string]$last, [string]$name, [string]$display,
                 $sam = $null, $upn = $null, $address = $null, [bool]$keepOld = $true) {
    $logon = $null -ne $sam
    [UnifiedDirectoryManager.Models.UserRenameRequest]::new($first, $last, $name, $display, $logon, $sam, $upn, $address, $keepOld)
}
function Strings([string[]]$items) { $l = [System.Collections.Generic.List[string]]::new(); foreach ($i in $items) { $l.Add($i) }; return ,$l }
function Map() { return [System.Collections.Generic.Dictionary[string,string]]::new([System.StringComparer]::OrdinalIgnoreCase) }

$DOM   = 'DC=contoso,DC=net'
$JANE  = "CN=Jane Doe,OU=Staff,$DOM"
$GUID  = '22222222-3333-4444-5555-666666666666'
$SID   = 'S-1-5-21-100-200-300-2201'
$BOSS  = "CN=Pat Boss,OU=Staff,$DOM"
$BGUID = '77777777-6666-5555-4444-333333333333'

$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ("udm-userrename-test-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
$storeN = 0
function Stores() {
    $script:storeN++
    $t = [UnifiedDirectoryManager.Services.TemplateStore]::new((Join-Path $tmp "templates$storeN"))
    $s = [UnifiedDirectoryManager.Services.ScenarioStore]::new((Join-Path $tmp "scenarios$storeN"))
    return @{ T = $t; S = $s }
}

# Jane Doe: a mailbox user whose logon names and addresses were all made from first.last, with an alias in a second
# domain, an unrelated alias, an X500 address and a home folder named after her logon name.
function UserFake() {
    $f = New-Object UnifiedDirectoryManager.TestSupport.FakeDirectoryService
    $f.Objects[$JANE] = [UnifiedDirectoryManager.Models.AdAttribute[]]@(
        (Multi 'objectClass' @('top', 'person', 'organizationalPerson', 'user')),
        $Fake::Attr('cn', 'Jane Doe'), $Fake::Attr('givenName', 'Jane'), $Fake::Attr('sn', 'Doe'),
        $Fake::Attr('displayName', 'Jane Doe'), $Fake::Attr('sAMAccountName', 'jane.doe'),
        $Fake::Attr('userPrincipalName', 'jane.doe@contoso.com'), $Fake::Attr('mail', 'jane.doe@contoso.com'),
        (Multi 'proxyAddresses' @('SMTP:jane.doe@contoso.com', 'smtp:jane.doe@danner.com', 'smtp:jd@contoso.com', 'X500:/o=Old/cn=Jane')),
        $Fake::Attr('mailNickname', 'jane.doe'), $Fake::Attr('homeDirectory', '\\files\home\jane.doe'),
        $Fake::Attr('objectGUID', $GUID), $Fake::Attr('objectSid', $SID))
    $f.ObjectGuids[$JANE] = $GUID
    $f.Sids[$SID] = $JANE
    $f.ObjectGuids[$BOSS] = $BGUID
    return $f
}
function CloudUser([string]$id, [string]$name, [string]$upn, [bool]$synced, $sid) {
    [UnifiedDirectoryManager.Models.CloudUserNaming]::new($id, $name, $upn, $upn, [string[]]@(), $synced, $sid)
}
function Service($f, $graph, $ex, $maint) { [UnifiedDirectoryManager.Services.UserRenameService]::new($f, $graph, $ex, $maint) }

try {

Write-Host "`n--- logon names and addresses ---"
Check 'a user''s pre-Windows 2000 name may be 20 characters'   $null ($Naming::SamProblem('x' * 20))
Check '  but not 21'                                          $true ([string]$Naming::SamProblem('x' * 21) -like '*at most 20*')
Check '  nor hold a forbidden character'                      $true ([string]$Naming::SamProblem('jane;doe') -like '*;*')
Check '  nor end with a period'                               $true ($null -ne $Naming::SamProblem('jane.'))
Check 'a UPN is fine'                                         $null ($Naming::UpnProblem('jane.smith@contoso.com'))
Check '  but not with a space'                                $true ([string]$Naming::UpnProblem('jane smith@contoso.com') -like '*spaces*')
Check '  nor without an @'                                    $true ($null -ne $Naming::UpnProblem('jane.smith'))
Check '  nor with two'                                        $true ($null -ne $Naming::UpnProblem('jane@smith@contoso.com'))
Check '  nor with two periods in a row'                       $true ($null -ne $Naming::UpnProblem('jane..smith@contoso.com'))
Check '  nor with no domain after the @'                      $true ($null -ne $Naming::UpnProblem('jane.smith@contoso'))
# The logon name and the UPN prefix differ here, so each rule is seen on its own.
Check 'an address made from the logon name follows it'        'jsmith@contoso.com' ($Naming::SuggestAddress('jdoe@contoso.com', 'jdoe', 'jsmith', 'jane.doe@contoso.com', 'jane.smith@contoso.com'))
Check '  so does one made from the UPN'                       'jsmith@contoso.com' ($Naming::SuggestAddress('jdoe@contoso.com', 'doej', 'smithj', 'jdoe@contoso.com', 'jsmith@contoso.com'))
Check '  and one made from neither gets no guess'             $null ($Naming::SuggestAddress('sales@contoso.com', 'jane.doe', 'jane.smith', 'jane.doe@contoso.com', 'jane.smith@contoso.com'))
$cur = [string[]]@('SMTP:jane.doe@contoso.com', 'smtp:jane.doe@danner.com', 'smtp:jd@contoso.com', 'X500:/o=Old/cn=Jane')
$map = $Naming::LocalPartMap('jane.doe@contoso.com', 'jane.smith@contoso.com', 'jane.doe', 'jane.smith', 'jane.doe@contoso.com', 'jane.smith@contoso.com')
$plan = $Naming::PlanProxyAddresses($cur, 'jane.doe@contoso.com', 'jane.smith@contoso.com', $map, $true)
$a = @($plan.Addresses)
CheckExact 'the new address is the primary, first'            'SMTP:jane.smith@contoso.com' $a[0]
Check '  the alias in the other domain gets a new-name twin'  $true ($a -ccontains 'smtp:jane.smith@danner.com')
Check '  the old primary stays, as an alias'                  $true ($a -ccontains 'smtp:jane.doe@contoso.com')
Check '  and is no longer the primary'                        $false ($a -ccontains 'SMTP:jane.doe@contoso.com')
Check '  the old alias in the other domain stays too'         $true ($a -ccontains 'smtp:jane.doe@danner.com')
Check '  an alias made from neither name is left alone'       $true ($a -ccontains 'smtp:jd@contoso.com')
Check '  and so is the X500 address'                          $true ($a -ccontains 'X500:/o=Old/cn=Jane')
Check '  nothing is listed twice'                             6 $a.Count
Check '  the new addresses are reported as added'             'jane.smith@contoso.com;jane.smith@danner.com' (@($plan.Added) -join ';')
$plan = $Naming::PlanProxyAddresses($cur, 'jane.doe@contoso.com', 'jane.smith@contoso.com', $map, $false)
$a = @($plan.Addresses)
Check 'not keeping them drops the old-name addresses'         $false (($a -contains 'smtp:jane.doe@contoso.com') -or ($a -contains 'smtp:jane.doe@danner.com'))
Check '  and reports them as removed'                         'jane.doe@contoso.com;jane.doe@danner.com' (@($plan.Removed) -join ';')
Check '  but keeps what was not made from the old name'       $true (($a -ccontains 'smtp:jd@contoso.com') -and ($a -ccontains 'X500:/o=Old/cn=Jane'))
$plan = $Naming::PlanProxyAddresses([string[]]@('SMTP:jane.doe@contoso.com'), 'jane.doe@contoso.com', 'jane.doe@fabrikam.com', (Map), $false)
Check 'a change of domain alone still replaces the old primary' 'jane.doe@contoso.com' (@($plan.Removed) -join ';')
$plan = $Naming::PlanProxyAddresses([string[]]@(), 'jane.doe@contoso.com', 'jane.smith@contoso.com', $map, $true)
Check 'a user with mail but no proxies keeps the old address' 'SMTP:jane.smith@contoso.com;smtp:jane.doe@contoso.com' (@($plan.Addresses) -join ';')
Check 'a home folder named after the old logon name is found' 1 @($Naming::PathsNamingOldLogon('jane.doe', [System.ValueTuple[string,string]]::new('Home folder', '\\files\home\jane.doe'))).Count
Check '  but not one that merely contains it'                 0 @($Naming::PathsNamingOldLogon('jane', [System.ValueTuple[string,string]]::new('Home folder', '\\files\home\janet'))).Count

Write-Host "`n--- reading the user ---"
$f = UserFake; $graph = New-Object UnifiedDirectoryManager.TestSupport.RenameGraphService
$ex = New-Object UnifiedDirectoryManager.TestSupport.RenameExchangeService
$svc = Service $f $graph $ex $null
$s = Run ($svc.LoadAsync((Source $Origin::OnPremDn $JANE), $None))
Check 'every name is read'                                    'Jane|Doe|Jane Doe|Jane Doe|jane.doe|jane.doe@contoso.com' "$($s.FirstName)|$($s.LastName)|$($s.Name)|$($s.DisplayName)|$($s.SamAccountName)|$($s.Upn)"
Check '  with the primary address from the proxies'           'jane.doe@contoso.com' $s.PrimaryAddress
Check '  and the GUID and SID'                                "$GUID|$SID" "$($s.ObjectGuid)|$($s.Sid)"
$fc = UserFake
$fc.Objects["CN=PC1,OU=Computers,$DOM"] = [UnifiedDirectoryManager.Models.AdAttribute[]]@((Multi 'objectClass' @('top', 'person', 'organizationalPerson', 'user', 'computer')), $Fake::Attr('cn', 'PC1'))
Check 'a computer is not renamed here'                        $true ([string](Run ((Service $fc $graph $ex $null).LoadAsync((Source $Origin::OnPremDn "CN=PC1,OU=Computers,$DOM"), $None))) -like '*Only user accounts*')
$graph.Users['jane-cloud'] = CloudUser 'jane-cloud' 'Jane Doe' 'jane.doe@contoso.com' $true $SID
$s2 = Run ($svc.LoadAsync((Source $Origin::CloudUser 'jane-cloud'), $None))
Check 'a synced user opened from the cloud is found in AD by SID' "$JANE|True" "$(Safe { $s2.Dn })|$(Safe { $s2.RedirectedFromCloud })"
Check '  also when opened by its UPN, as a mailbox is'        $JANE (Safe { (Run ($svc.LoadAsync((Source $Origin::CloudUser 'jane.doe@contoso.com'), $None))).Dn })
$graph.Users['cloud-only'] = CloudUser 'cloud-only' 'Cloud Person' 'cloud.person@contoso.com' $false $null
Check 'a cloud-only user is refused, saying why'              $true ([string](Run ($svc.LoadAsync((Source $Origin::CloudUser 'cloud-only'), $None))) -like '*only in Microsoft 365*')

Write-Host "`n--- checks: names ---"
$c = Run ($svc.CheckAsync($s, (Request 'Jane' 'Smith' 'Jane Smith' 'Jane Smith'), $None))
Check 'a names-only rename lists the names'                   'Last name|Full name|Display name' (@($c.Changes | ForEach-Object { $_.What }) -join '|')
Check '  and nothing else'                                    0 $c.Problems.Count
[void]$f.ExistingDns.Add("CN=Jane Smith,OU=Staff,$DOM")
$c = Run ($svc.CheckAsync($s, (Request 'Jane' 'Smith' 'Jane Smith' 'Jane Smith'), $None))
Check 'a full name taken in the OU is refused'                $true ((Joined $c.Problems) -like '*already called*')
$f.ExistingDns.Clear()
$c = Run ($svc.CheckAsync($s, (Request 'Jane' 'Doe' 'jane doe' 'Jane Doe'), $None))
Check 'changing only the case is not a clash'                 0 $c.Problems.Count
$c = Run ($svc.CheckAsync($s, (Request 'Jane' 'Smith' 'Jane Smith' ''), $None))
Check 'a display name can''t be blanked'                      $true ((Joined $c.Problems) -like '*display name*')
$c = Run ($svc.CheckAsync($s, (Request 'Jane' 'Doe' 'Jane Doe' 'Jane Doe'), $None))
Check 'an unchanged request has nothing to apply'             $false $c.CanApply

Write-Host "`n--- checks: logon names ---"
$full = Request 'Jane' 'Smith' 'Jane Smith' 'Jane Smith' 'jane.smith' 'jane.smith@contoso.com' 'jane.smith@contoso.com'
$c = Run ($svc.CheckAsync($s, $full, $None))
Check 'a full rename lists every change'                      $true ((@($c.Changes | ForEach-Object { $_.What }) -join '|') -like '*Pre-Windows 2000*User logon name*Primary email*New alias*Old address*mailNickname*')
Check '  with no problems'                                    '' (Joined $c.Problems)
Check '  warns what the user will notice'                     $true ((Joined $c.Warnings) -like '*OneDrive*sign out*')
Check '  and that the home folder still has the old name'     $true ((Joined $c.Warnings) -like '*Home folder*\\files\home\jane.doe*')
Check '  and no sign-in mismatch note, both changing'      $false ((Joined $c.Warnings) -like '*stays the user''s sign-in name*')
$c = Run ($svc.CheckAsync($s, (Request 'Jane' 'Smith' 'Jane Smith' 'Jane Smith' 'jane.smith.from.sales' 'jane.smith@contoso.com' 'jane.smith@contoso.com'), $None))
Check 'a logon name over 20 characters is refused'            $true ((Joined $c.Problems) -like '*at most 20*')
[void]$f.ExistingSams.Add('jane.smith')
$c = Run ($svc.CheckAsync($s, $full, $None))
Check 'a logon name in use is refused'                        $true ((Joined $c.Problems) -like '*already used*')
$f.ExistingSams.Clear()
$f.UpnOwners['jane.smith@contoso.com'] = [System.Collections.Generic.List[string]]@("CN=Other Jane,OU=Staff,$DOM")
$c = Run ($svc.CheckAsync($s, $full, $None))
Check 'a UPN another AD account has is refused'               $true ((Joined $c.Problems) -like '*logon name of Other Jane*')
$f.UpnOwners.Clear()
$graph.Users['someone'] = CloudUser 'someone' 'Jane Smith (cloud)' 'jane.smith@contoso.com' $false $null
$c = Run ($svc.CheckAsync($s, $full, $None))
Check 'a UPN a cloud-only account has is refused'             $true ((Joined $c.Problems) -like '*Jane Smith (cloud)*Microsoft 365*')
[void]$graph.Users.Remove('someone')
$c = Run ($svc.CheckAsync($s, (Request 'Jane' 'Smith' 'Jane Smith' 'Jane Smith' 'jane.smith' 'jane.smith@unverified.example' 'jane.smith@contoso.com'), $None))
Check 'a synced user''s UPN must be in a verified domain'     $true ((Joined $c.Problems) -like '*unverified.example*not a verified domain*')
[void]$graph.Users.Remove('jane-cloud')
$c = Run ($svc.CheckAsync($s, (Request 'Jane' 'Smith' 'Jane Smith' 'Jane Smith' 'jane.smith' 'jane.smith@unverified.example' 'jane.smith@contoso.com'), $None))
Check '  but an unsynced user''s need not be'                 $false ((Joined $c.Problems) -like '*verified domain*')
$graph.Users['jane-cloud'] = CloudUser 'jane-cloud' 'Jane Doe' 'jane.doe@contoso.com' $true $SID
$graph.FailVerifiedDomains = $true
$c = Run ($svc.CheckAsync($s, (Request 'Jane' 'Smith' 'Jane Smith' 'Jane Smith' 'jane.smith' 'jane.smith@fabrikam.com' 'jane.smith@contoso.com'), $None))
Check 'domains that can''t be read are a warning, not a pass' $true ((Joined $c.Warnings) -like '*Could not check the tenant''s verified domains*')
$graph.FailVerifiedDomains = $false

Write-Host "`n--- checks: addresses ---"
$f.AddressOwners['jane.smith@danner.com'] = [System.Collections.Generic.List[string]]@("CN=J Smith,OU=Staff,$DOM")
$c = Run ($svc.CheckAsync($s, $full, $None))
Check 'a new alias held in AD is refused'                     $true ((Joined $c.Problems) -like '*jane.smith@danner.com already belongs to J Smith*')
$f.AddressOwners.Clear()
$graph.AddressOwners['jane.smith@contoso.com'] = [System.Collections.Generic.List[UnifiedDirectoryManager.Models.CloudAddressOwner]]@(
    [UnifiedDirectoryManager.Models.CloudAddressOwner]::new('grp-1', 'Smith Team', 'Group', $null))
$c = Run ($svc.CheckAsync($s, $full, $None))
Check 'an address held only in Microsoft 365 is refused'      $true ((Joined $c.Problems) -like '*Smith Team*Microsoft 365*')
$graph.AddressOwners['jane.smith@contoso.com'] = [System.Collections.Generic.List[UnifiedDirectoryManager.Models.CloudAddressOwner]]@(
    [UnifiedDirectoryManager.Models.CloudAddressOwner]::new('jane-cloud', 'Jane Doe', 'User', $SID))
$c = Run ($svc.CheckAsync($s, $full, $None))
Check '  but the user''s own cloud copy is not a clash'       0 $c.Problems.Count
$graph.AddressOwners.Clear()
$ex.Held.Add([System.ValueTuple]::Create([UnifiedDirectoryManager.Models.RecipientConflict]::new('contact-1', 'Partner Jane', 'MailContact', 'Address', $null), 'jane.smith@danner.com'))
$c = Run ($svc.CheckAsync($s, $full, $None))
Check 'an address only Exchange knows (a contact) is refused' $true ((Joined $c.Problems) -like '*Partner Jane*Exchange Online*')
$ex.Held.Clear()
$ex.Held.Add([System.ValueTuple]::Create([UnifiedDirectoryManager.Models.RecipientConflict]::new('jane-exo', 'Jane Doe', 'UserMailbox', 'Address', 'jane-cloud'), 'jane.smith@danner.com'))
$c = Run ($svc.CheckAsync($s, $full, $None))
Check '  but the user''s own mailbox is not'                  0 $c.Problems.Count
$ex.Held.Clear()
$drop = Request 'Jane' 'Smith' 'Jane Smith' 'Jane Smith' 'jane.smith' 'jane.smith@contoso.com' 'jane.smith@contoso.com' $false
$c = Run ($svc.CheckAsync($s, $drop, $None))
Check 'removing the old addresses is warned about'            $true ((Joined $c.Warnings) -like '*jane.doe@contoso.com is removed*rejected*')
$graph.SignedIn = $false
$c = Run ($svc.CheckAsync($s, $full, $None))
Check 'signed out, the cloud checks are said to be skipped'   $true ((Joined $c.Warnings) -like '*not checked for the new addresses*')
$graph.SignedIn = $true

Write-Host "`n--- the rename ---"
$f = UserFake; $f.StoreWrites = $true
$st = Stores; $maint = [UnifiedDirectoryManager.Services.ReferenceMaintenance]::new($f, $st.T, $st.S)
$tpl = New-Object UnifiedDirectoryManager.Models.UserTemplate; $tpl.Name = 'Reports to Jane'; $tpl.AttributeDefaults['manager'] = $JANE
$st.T.Save($tpl, $null)
$sc = New-Object UnifiedDirectoryManager.Models.Scenario; $sc.Name = 'Leaver to Jane'
$step = New-Object UnifiedDirectoryManager.Models.ScenarioStep
$fwd = New-Object UnifiedDirectoryManager.Models.ForwardingTargetRef; $fwd.Identity = 'jane.doe@contoso.com'; $fwd.Name = 'Jane Doe'; $step.ForwardingTarget = $fwd
$sc.Steps.Add($step); $st.S.Save($sc, $null)
$svc = Service $f $graph $ex $maint
$s = Run ($svc.LoadAsync((Source $Origin::OnPremDn $JANE), $None))
$o = Run ($svc.ApplyAsync($s, $full, $None))
Check 'everything but the name in the tree goes in ONE modify' 1 $f.Writes.Count
Check '  the changed names, logon names, address, alias, in order' 'sn,displayName,sAMAccountName,userPrincipalName,mail,proxyAddresses,mailNickname' (@($f.Writes[0].Item2 | ForEach-Object { $_.LdapName }) -join ',')
$px = @($f.Writes[0].Item2 | Where-Object { $_.LdapName -eq 'proxyAddresses' })[0].Values
CheckExact '  the proxies as planned'                         'SMTP:jane.smith@contoso.com;smtp:jane.doe@contoso.com;smtp:jane.smith@danner.com;smtp:jane.doe@danner.com;smtp:jd@contoso.com;X500:/o=Old/cn=Jane' ($px -join ';')
Check 'then the name in the tree, by modify-DN'               "$JANE>Jane Smith" (Safe { "$($f.Renames[0].Item1)>$($f.Renames[0].Item2)" })
Check 'the outcome is the new DN'                             "CN=Jane Smith,OU=Staff,$DOM" $o.Dn
Check '  read back from AD'                                   'jane.smith|jane.smith@contoso.com|jane.smith@contoso.com' "$($o.ActualSamAccountName)|$($o.ActualUpn)|$($o.ActualPrimaryAddress)"
Check '  and it succeeded'                                    $true $o.Succeeded
Check 'a template managed by her follows her'                 "CN=Jane Smith,OU=Staff,$DOM" ($st.T.LoadAll()[0].AttributeDefaults['manager'])
Check '  and learns her GUID'                                 $GUID ($st.T.LoadAll()[0].ManagerGuid)
Check 'a scenario forwarding to her uses the new address'     'jane.smith@contoso.com|Jane Smith' "$($st.S.LoadAll()[0].Steps[0].ForwardingTarget.Identity)|$($st.S.LoadAll()[0].Steps[0].ForwardingTarget.Name)"
Check '  and the operator is told'                            $true ((Joined $o.Notes) -like '*Updated 2 template*')
Check '  as is that the old address still delivers'           $true ((Joined $o.Notes) -like '*jane.doe@contoso.com still delivers*')

$f = UserFake; $svc = Service $f $graph $ex $null
$s = Run ($svc.LoadAsync((Source $Origin::OnPremDn $JANE), $None))
$o = Run ($svc.ApplyAsync($s, (Request 'Jane' 'Smith' 'Jane Smith' 'Jane Smith'), $None))
Check 'a names-only rename writes only the changed names'     'sn,displayName' (@($f.Writes[0].Item2 | ForEach-Object { $_.LdapName }) -join ',')

# The email address on its own: a new name and address, the same sign-in name.
$f = UserFake; $f.StoreWrites = $true; $svc = Service $f $graph $ex $null
$s = Run ($svc.LoadAsync((Source $Origin::OnPremDn $JANE), $None))
$mailOnly = Request 'Jane' 'Smith' 'Jane Smith' 'Jane Smith' $null $null 'jane.smith@contoso.com'
$c = Run ($svc.CheckAsync($s, $mailOnly, $None))
$what = @($c.Changes | ForEach-Object { $_.What }) -join '|'
Check 'the email can change without the logon name'           $false ($what -like '*Pre-Windows*' -or $what -like '*User logon name*')
Check '  listing the address changes'                         $true ($what -like '*Primary email address*New alias*Old address*')
Check '  and warning that the sign-in name stays as it was'   $true ((Joined $c.Warnings) -like '*jane.doe@contoso.com stays the user''s sign-in name*')
Check '  but not that the user must sign in again'            $false ((Joined $c.Warnings) -like '*OneDrive*')
$o = Run ($svc.ApplyAsync($s, $mailOnly, $None))
Check 'an email-only rename writes the address and alias'     'sn,displayName,mail,proxyAddresses,mailNickname' (@($f.Writes[0].Item2 | ForEach-Object { $_.LdapName }) -join ',')
Check '  with the old-name alias given a twin'                $true (@($f.Writes[0].Item2 | Where-Object { $_.LdapName -eq 'proxyAddresses' })[0].Values -ccontains 'smtp:jane.smith@danner.com')
Check '  and leaves the logon names alone'                    'jane.doe|jane.doe@contoso.com|jane.smith@contoso.com' "$($o.ActualSamAccountName)|$($o.ActualUpn)|$($o.ActualPrimaryAddress)"
# And the logon name without the address.
$f = UserFake; $svc = Service $f $graph $ex $null
$s = Run ($svc.LoadAsync((Source $Origin::OnPremDn $JANE), $None))
$logonOnly = Request 'Jane' 'Smith' 'Jane Smith' 'Jane Smith' 'jane.smith' 'jane.smith@contoso.com' $null
$c = Run ($svc.CheckAsync($s, $logonOnly, $None))
Check 'a logon-only rename does not warn about the match'     $false ((Joined $c.Warnings) -like '*stays the user''s sign-in name*')
$o = Run ($svc.ApplyAsync($s, $logonOnly, $None))
Check '  and writes no address'                               'sn,displayName,sAMAccountName,userPrincipalName,mailNickname' (@($f.Writes[0].Item2 | ForEach-Object { $_.LdapName }) -join ',')
$f = UserFake; [void]$f.FailWritesFor.Add($JANE); $svc = Service $f $graph $ex $null
$s = Run ($svc.LoadAsync((Source $Origin::OnPremDn $JANE), $None))
$o = Run ($svc.ApplyAsync($s, $full, $None))
Check 'a refused modify renames nothing'                      0 $f.Renames.Count
Check '  and says nothing was changed'                        $true ([string]$o.Error -like 'Nothing was changed*')
$f = UserFake; [void]$f.FailRenamesFor.Add($JANE); $svc = Service $f $graph $ex $null
$s = Run ($svc.LoadAsync((Source $Origin::OnPremDn $JANE), $None))
$o = Run ($svc.ApplyAsync($s, $full, $None))
Check 'a refused modify-DN after the modify'                  $true $o.NamePending
Check '  says exactly that'                                   $true ([string]$o.Error -like '*other names were changed*full name*not*')
Check '  and keeps the old DN'                                $JANE $o.Dn
# The user is renamed before any template is touched: a template that cannot be saved must not turn the rename
# into a reported failure.
$f = UserFake; $st = Stores
$st.T.Save((& { $t = New-Object UnifiedDirectoryManager.Models.UserTemplate; $t.Name = 'Read-only'; $t.AttributeDefaults['manager'] = $JANE; $t }), $null)
Get-ChildItem $st.T.TemplatesDirectory -File | ForEach-Object { $_.IsReadOnly = $true }
$svc = Service $f $graph $ex ([UnifiedDirectoryManager.Services.ReferenceMaintenance]::new($f, $st.T, $st.S))
$s = Run ($svc.LoadAsync((Source $Origin::OnPremDn $JANE), $None))
$o = Run ($svc.ApplyAsync($s, (Request 'Jane' 'Smith' 'Jane Smith' 'Jane Smith'), $None))
Check 'a template that cannot be saved does not fail the rename' $true (Safe { $o.Succeeded })

Write-Host "`n--- a template's default manager is kept by GUID ---"
$f = UserFake; $st = Stores
$tpl = New-Object UnifiedDirectoryManager.Models.UserTemplate; $tpl.Name = 'Managed'; $tpl.AttributeDefaults['manager'] = $BOSS
$st.T.Save($tpl, $null)
$maint = [UnifiedDirectoryManager.Services.ReferenceMaintenance]::new($f, $st.T, $st.S)
$sweep = Run ($maint.UpgradeAllAsync($None))
Check 'the sweep gives an old template its manager''s GUID'   $BGUID ($st.T.LoadAll()[0].ManagerGuid)
$moved = "CN=Pat Boss,OU=Leaders,$DOM"
$f.ObjectGuids.Remove($BOSS) | Out-Null; $f.ObjectGuids[$moved] = $BGUID
$sweep = Run ($maint.UpgradeAllAsync($None))
Check 'a manager moved in ADUC is followed'                   $moved ($st.T.LoadAll()[0].AttributeDefaults['manager'])
$f.ObjectGuids.Remove($moved) | Out-Null; $f.ObjectGuids[$moved] = 'aaaaaaaa-0000-0000-0000-000000000000'
$sweep = Run ($maint.UpgradeAllAsync($None))
Check 'a deleted manager is reported missing'                 $true ((Joined $sweep.Missing) -like '*manager Pat Boss*')
Check '  and not replaced by whoever has the DN now'          $BGUID ($st.T.LoadAll()[0].ManagerGuid)
$f.ObjectGuids[$moved] = $BGUID
# Moving him in this app: the GUID is at the new DN, and the template is pointed there without waiting for a sweep.
$f.ObjectGuids.Remove($moved) | Out-Null; $f.ObjectGuids["CN=Pat Boss,OU=Board,$DOM"] = $BGUID
[void](Run ($maint.RetargetMovedAsync($moved, "CN=Pat Boss,OU=Board,$DOM", $false)))
Check 'moving a user in this app retargets its references'    "CN=Pat Boss,OU=Board,$DOM" ($st.T.LoadAll()[0].AttributeDefaults['manager'])
$dlg = New-Object UnifiedDirectoryManager.TestSupport.InertDialogService
$editor = [UnifiedDirectoryManager.ViewModels.TemplateEditorViewModel]::new($st.T, $dlg,
    [UnifiedDirectoryManager.Services.SettingsStore]::new((Join-Path $tmp 'settings')), (New-Object UnifiedDirectoryManager.Services.AppSettings))
$editor.SelectedTemplate = @($editor.Templates | Where-Object Name -eq 'Managed')[0]
$editor.Description = 'edited'
$editor.SaveCommand.Execute($null)
Check 'saving a template keeps its manager''s GUID'           $BGUID (@($st.T.LoadAll() | Where-Object Name -eq 'Managed')[0]).ManagerGuid

Write-Host "`n--- the dialog's view model ---"
$f = UserFake; $f.StoreWrites = $true; $graph = New-Object UnifiedDirectoryManager.TestSupport.RenameGraphService
$ex = New-Object UnifiedDirectoryManager.TestSupport.RenameExchangeService
$dlg = New-Object UnifiedDirectoryManager.TestSupport.InertDialogService
$std = New-Object UnifiedDirectoryManager.Models.UserTemplate; $std.Name = 'Standard'
$std.AttributeDefaults['sAMAccountName'] = '{first}.{last}'; $std.AttributeDefaults['displayName'] = '{first} {last}'
$std.AttributeDefaults['mail'] = '{sam}@contoso.com'; $std.AttributeDefaults['userPrincipalName'] = '{sam}@contoso.com'
$short = New-Object UnifiedDirectoryManager.Models.UserTemplate; $short.Name = 'Initial+last'
$short.AttributeDefaults['sAMAccountName'] = '{firstInitial}{last}'
$templates = [UnifiedDirectoryManager.Models.UserTemplate[]]@($short, $std)
$synced = [System.Collections.Generic.List[string]]::new()
$sync = [System.Func[System.Threading.CancellationToken, System.Threading.Tasks.Task[string]]]{
    param($ct) $synced.Add('sync'); [System.Threading.Tasks.Task]::FromResult('A delta sync was started.') }.GetNewClosure()
function UserVm($fake, $syncNow) {
    [UnifiedDirectoryManager.ViewModels.RenameUserViewModel]::new((Service $fake $graph $ex $null), $dlg, (Source $Origin::OnPremDn $JANE), $templates, $null, $syncNow)
}
$vm = UserVm $f $sync
[void](Run ($vm.LoadAsync()))
Check 'the form opens with the current names'                 'Jane|Doe|Jane Doe|Jane Doe' "$($vm.FirstName)|$($vm.LastName)|$($vm.Name)|$($vm.DisplayName)"
Check '  on the template her logon name was made with'        'Standard' $vm.SelectedNamingChoice.Label
$vm.LastName = 'Smith'
Check 'the full and display name follow the last name'        'Jane Smith|Jane Smith' "$($vm.Name)|$($vm.DisplayName)"
Check '  but the logon names do not, unasked'                 'jane.doe|jane.doe@contoso.com' "$($vm.SamAccountName)|$($vm.Upn)"
$vm.ChangeLogon = $true
Check 'ticking the logon name suggests new logon names'       'jane.smith|jane.smith@contoso.com' "$($vm.SamAccountName)|$($vm.Upn)"
Check '  and ticks the address too, with a new one'           'True|jane.smith@contoso.com' "$($vm.ChangeAddress)|$($vm.NewAddress)"
$vm.LastName = 'Smythe'
Check '  which keep following the name'                       'jane.smythe|jane.smythe@contoso.com' "$($vm.SamAccountName)|$($vm.NewAddress)"
$vm.SamAccountName = 'jsmythe'
$vm.LastName = 'Smith'
Check '  until one is edited by hand'                         'jsmythe' $vm.SamAccountName
Check '  and then the UPN and address follow what was typed'  'jsmythe@contoso.com|jsmythe@contoso.com' "$($vm.Upn)|$($vm.NewAddress)"
$vm.ChangeLogon = $false
Check 'unticking the logon name puts it back'                 'jane.doe|jane.doe@contoso.com' "$($vm.SamAccountName)|$($vm.Upn)"
Check '  leaving the address to its own box'                  'True|jane.smith@contoso.com' "$($vm.ChangeAddress)|$($vm.NewAddress)"
Check '  so an email-only request is possible'                'False||jane.smith@contoso.com' "$($vm.BuildRequest().ChangeLogon)|$($vm.BuildRequest().SamAccountName)|$($vm.BuildRequest().NewPrimaryAddress)"
$vm.ChangeAddress = $false
Check 'unticking the address puts it back'                    'jane.doe@contoso.com' $vm.NewAddress
Check '  and a names-only request carries neither'            'False||' "$($vm.BuildRequest().ChangeLogon)|$($vm.BuildRequest().SamAccountName)|$($vm.BuildRequest().NewPrimaryAddress)"
$vmMail = UserVm (UserFake) $null
[void](Run ($vmMail.LoadAsync()))
$vmMail.LastName = 'Smith'; $vmMail.ChangeAddress = $true
Check 'ticking only the address suggests one from the new name' 'jane.smith@contoso.com|jane.doe' "$($vmMail.NewAddress)|$($vmMail.SamAccountName)"
$vm.ChangeLogon = $true
$vm.KeepOldAddress = $false
Check 'not keeping the old address is in the request'         $false $vm.BuildRequest().KeepOldAddresses
$vm.KeepOldAddress = $true
$dlg.ConfirmAnswer = $false
[void](Run ($vm.RenameCommand.ExecuteAsync($null)))
Check 'declining the confirmation writes nothing'             '0|0' "$($f.Writes.Count)|$($f.Renames.Count)"
Check '  and the confirmation listed the changes'             $true ((@($dlg.ConfirmationLines[$dlg.ConfirmationLines.Count - 1]) -join ' ') -like '*Last name: Doe*Smith*User logon name (UPN): jane.doe@contoso.com*jane.smith@contoso.com*')
$dlg.ConfirmAnswer = $true
[void](Run ($vm.RenameCommand.ExecuteAsync($null)))
Check 'confirming renames the user'                           "CN=Jane Smith,OU=Staff,$DOM" (Safe { $vm.Outcome.Dn })
Check '  and the dialog shows it is done'                     'True|Close|False' "$($vm.IsDone)|$($vm.CloseLabel)|$($vm.ShowRenameButton)"
Check '  with the logon names AD now holds'                   $true ((Joined $vm.ResultLines) -like '*Logon names: jane.smith*jane.smith@contoso.com*')
Check 'a rename offers Sync now'                              $true $vm.ShowSyncNow
[void](Run ($vm.SyncNowCommand.ExecuteAsync($null)))
Check '  which runs the sync'                                 1 $synced.Count
$vm2 = UserVm (UserFake) $null
[void](Run ($vm2.LoadAsync()))
Check 'no Entra Connect server, no Sync now, even after'      $false $vm2.ShowSyncNow
# A rename that stops halfway: the names and addresses were written, the name in the tree was refused. The dialog
# stays open with what was typed, and trying again finishes only what is left.
$fHalf = UserFake; $fHalf.StoreWrites = $true; [void]$fHalf.FailRenamesFor.Add($JANE)
$vmH = UserVm $fHalf $null
[void](Run ($vmH.LoadAsync()))
$vmH.LastName = 'Smith'; $vmH.ChangeLogon = $true
[void](Run ($vmH.RenameCommand.ExecuteAsync($null)))
Check 'a half-finished rename leaves Rename offered'          'False|True' "$($vmH.IsDone)|$($vmH.ShowRenameButton)"
Check '  with the names typed still there'                    'Smith|Jane Smith|Jane Smith' "$($vmH.LastName)|$($vmH.Name)|$($vmH.DisplayName)"
$fHalf.FailRenamesFor.Clear()
[void](Run ($vmH.RenameCommand.ExecuteAsync($null)))
Check 'trying again renames the user'                         "CN=Jane Smith,OU=Staff,$DOM" (Safe { $vmH.Outcome.Dn })
Check '  without writing the other names a second time'       1 $fHalf.Writes.Count
$fBad = UserFake; [void]$fBad.ExistingSams.Add('jane.smith')
$vm3 = UserVm $fBad $null
[void](Run ($vm3.LoadAsync()))
$before = $dlg.Confirmations.Count
$vm3.LastName = 'Smith'; $vm3.ChangeLogon = $true
[void](Run ($vm3.RenameCommand.ExecuteAsync($null)))
Check 'a refused check is shown, not confirmed'               $before $dlg.Confirmations.Count
Check '  with the reason'                                     $true ($vm3.Status -like '*already used*')

Write-Host "`n--- what the operator sees ---"
$app = [UnifiedDirectoryManager.App]::new(); $app.ShutdownMode = 'OnExplicitShutdown'; $app.InitializeComponent()
$V = [System.Windows.Visibility]
$vm = UserVm (UserFake) $sync
$w = [UnifiedDirectoryManager.Views.Dialogs.RenameUserWindow]::new()
$w.DataContext = $vm; $w.Left = -4000; $w.ShowActivated = $false; $w.Show()
for ($i = 0; $i -lt 20; $i++) { Pump }
Check 'the names are always there'                            "$($V::Visible)|$($V::Visible)|$($V::Visible)|$($V::Visible)" "$($w.FindName('FirstNameBox').Visibility)|$($w.FindName('LastNameBox').Visibility)|$($w.FindName('NameBox').Visibility)|$($w.FindName('DisplayNameBox').Visibility)"
Check '  the logon names and address only once asked for'     "$($V::Collapsed)|$($V::Collapsed)|$($V::Collapsed)" "$($w.FindName('SamBox').Visibility)|$($w.FindName('UpnBox').Visibility)|$($w.FindName('AddressBox').Visibility)"
Check '  the email address is its own option'                 "$($V::Visible)|$($V::Visible)" "$($w.FindName('ChangeLogonBox').Visibility)|$($w.FindName('ChangeAddressBox').Visibility)"
$vm.ChangeLogon = $true; Pump
Check '  and then with the address and the keep-old option'   "$($V::Visible)|$($V::Visible)|$($V::Visible)|$($V::Visible)" "$($w.FindName('SamBox').Visibility)|$($w.FindName('UpnBox').Visibility)|$($w.FindName('AddressBox').Visibility)|$($w.FindName('KeepOldAddressBox').Visibility)"
Check '  which is ticked to begin with'                       $true $w.FindName('KeepOldAddressBox').IsChecked
$w.Close(); Pump

# The edit pane offers Rename… for a user, and follows the user to the new DN.
$pf = UserFake
$pane = [UnifiedDirectoryManager.ViewModels.EditPaneViewModel]::new($pf, $dlg, [System.Action[string]]{ param($m) }, (New-Object UnifiedDirectoryManager.TestSupport.InertGraphService), (New-Object UnifiedDirectoryManager.TestSupport.InertExchangeService))
[void](Run ($pane.LoadAsync($JANE, [UnifiedDirectoryManager.Models.AdObjectType]::User)))
$view = [UnifiedDirectoryManager.Views.Controls.EditPaneView]::new(); $view.DataContext = $pane
$host2 = [System.Windows.Window]::new(); $host2.Content = $view; $host2.Left = -4000; $host2.ShowActivated = $false; $host2.Show(); Pump; Pump
Check 'the edit pane offers Rename… for a user'               $V::Visible (Safe { $view.FindName('RenameButton').Visibility })
$newDn = "CN=Jane Smith,OU=Staff,$DOM"
$pf.Objects[$newDn] = $pf.Objects[$JANE]
$dlg.UserRenameOutcome = [UnifiedDirectoryManager.Models.UserRenameOutcome]::new($true, $newDn, 'Jane Smith', 'Jane Smith', 'jane.doe', 'jane.doe@contoso.com', $null, [string[]]@(), $null, $false)
[void](Run ($pane.RenameCommand.ExecuteAsync($null))); Pump
Check '  and follows the user to the new DN'                  $newDn $pane.CurrentDn
Check '  having opened the user dialog for the old one'       $JANE (Safe { $dlg.UserRenameRequests[$dlg.UserRenameRequests.Count - 1].Identity })
$host2.Close(); Pump

Write-Host "`n--- where a cloud user's Rename… is offered ---"
$RowT = [UnifiedDirectoryManager.Models.CloudObjectRow]
function CloudRow([string]$id, [string]$name, $kind, [string]$sync) {
    $r = $RowT::new()
    $RowT.GetProperty('Id').SetValue($r, $id)
    $RowT.GetProperty('DisplayName').SetValue($r, $name)
    $RowT.GetProperty('Kind').SetValue($r, $kind)
    if ($sync) { $r.Values['onPremisesSyncEnabled'] = $sync }
    return $r
}
$K = [UnifiedDirectoryManager.Models.CloudObjectKind]
$quiet = New-Object UnifiedDirectoryManager.TestSupport.InertGraphService
$quietEx = New-Object UnifiedDirectoryManager.TestSupport.InertExchangeService
$listPane = [UnifiedDirectoryManager.ViewModels.CloudObjectDetailViewModel]::new($quiet, $quietEx, $dlg)
$listPane.SetTarget((CloudRow 'u1' 'Jane Doe' $K::User 'Synced')); Pump
Check 'a synced user in the Entra list offers Rename…'        $true $listPane.CanRename
$listPane.SetTarget((CloudRow 'u2' 'Cloud Person' $K::User 'Cloud-only')); Pump
Check '  a cloud-only user does not'                          $false $listPane.CanRename
$mbRow = CloudRow 'mb1' 'Jane Doe' $K::Mailbox $null; $mbRow.Values['userPrincipalName'] = 'jane.doe@contoso.com'
$listPane.SetTarget($mbRow); Pump
Check '  a mailbox does'                                      $true $listPane.CanRename
$listPane.RenameCommand.Execute($null)
Check '  and is sent to the dialog by its UPN'                'CloudUser|jane.doe@contoso.com' (Safe { $r0 = $dlg.UserRenameRequests[$dlg.UserRenameRequests.Count - 1]; "$($r0.Origin)|$($r0.Identity)" })
$tab = [UnifiedDirectoryManager.ViewModels.CloudTabViewModel]::new($quiet, $quietEx, $dlg)
$tab.Detail.SetTarget((CloudRow 'u1' 'Jane Doe' $K::User 'Synced')); Pump
Check '  but not inside an on-prem user''s Cloud tab'         $false $tab.Detail.CanRename

Write-Host "`n--- a renamed user's cloud copy is found by SID ---"
$graph = New-Object UnifiedDirectoryManager.TestSupport.RenameGraphService
$graph.Users['jane-cloud'] = CloudUser 'jane-cloud' 'Jane Doe' 'jane.doe@contoso.com' $true $SID
$Lookup = [UnifiedDirectoryManager.Services.CloudUserLookup]
$key = Run ($Lookup::ResolveAsync($graph, $SID, 'jane.smith@contoso.com', $None))
Check 'the SID finds the cloud user before the new UPN syncs' 'jane-cloud|jane.doe@contoso.com' "$($key.Id)|$($key.Upn)"
$key = Run ($Lookup::ResolveAsync($graph, 'S-1-5-21-9-9-9-9', 'someone@contoso.com', $None))
Check '  and with no match the UPN is used as it is'          '|someone@contoso.com' "$($key.Id)|$($key.Upn)"
$ex = New-Object UnifiedDirectoryManager.TestSupport.RenameExchangeService
$xt = [UnifiedDirectoryManager.ViewModels.ExchangeTabViewModel]::new($ex, $graph, $dlg)
$xt.SetTarget([UnifiedDirectoryManager.Models.AdObjectType]::User, 'jane.smith@contoso.com', $SID)
[void](Run ($xt.LookUpMailboxCommand.ExecuteAsync($null)))
Check 'the Exchange tab looks the mailbox up by the cloud UPN' 'jane.doe@contoso.com' (Safe { $ex.MailboxLookups[0] })
$f = UserFake
$f.Objects[$JANE] = [UnifiedDirectoryManager.Models.AdAttribute[]]@($f.Objects[$JANE] | ForEach-Object { if ($_.LdapName -eq 'userPrincipalName') { $Fake::Attr('userPrincipalName', 'jane.smith@contoso.com') } else { $_ } })
$pane = [UnifiedDirectoryManager.ViewModels.EditPaneViewModel]::new($f, $dlg, [System.Action[string]]{ param($m) }, $graph, $ex)
[void](Run ($pane.LoadAsync($JANE, [UnifiedDirectoryManager.Models.AdObjectType]::User)))
for ($i = 0; $i -lt 10; $i++) { Pump }
Check 'Member Of reads cloud groups by the ID the SID found'  'jane-cloud' (Safe { $graph.UserGroupLookups[0] })
[void](Run ($pane.Exchange.LookUpMailboxCommand.ExecuteAsync($null)))
Check '  and its Exchange tab finds the mailbox by the cloud UPN' 'jane.doe@contoso.com' (Safe { $ex.MailboxLookups[$ex.MailboxLookups.Count - 1] })

}
finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}

Write-Host ""
Write-Host "pass=$pass fail=$fail"
if ($fail -gt 0) { exit 1 }
