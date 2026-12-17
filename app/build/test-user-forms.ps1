<#
.SYNOPSIS
  Behavioural tests for the detail fields every user-creating form shares: New User (from scratch or a template),
  Copy User, a Bulk Create row, and the template editor.

.DESCRIPTION
  The forms had drifted apart: New User showed title, company and description only when creating from scratch,
  Copy User had no company or description at all, Bulk Create dropped what was typed into them, and the template
  editor reached them only through generic rows. They now share one model (UserDetailsViewModel) behind one
  control (UserDetailsFields). This suite checks that each form shows that control, and that what is typed in it
  is what each form writes, including a field cleared over a template default.

  Templates live in a temporary folder that is deleted afterwards. Nothing here touches the operator's own files.

  STA because the windows are rendered.

  Run with:  pwsh -NoProfile -STA -File ./app/build/test-user-forms.ps1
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
function Safe([scriptblock]$block) { try { & $block } catch { "<error: $($_.Exception.Message)>" } }
function Run($task) {
    $n = 0; while (-not $task.IsCompleted -and $n -lt 200) { Pump; $n++ }
    if (-not $task.IsCompleted) { return '<still running>' }
    try { return $task.GetAwaiter().GetResult() } catch { return "<threw: $($_.Exception.InnerException.Message ?? $_.Exception.Message)>" }
}
function Dict([hashtable]$h) {
    $d = [System.Collections.Generic.Dictionary[string,string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($k in $h.Keys) { $d[$k] = [string]$h[$k] }
    return ,$d
}
function Preview($vm, [string]$ldap) { (@($vm.Preview | Where-Object { $_.LdapName -eq $ldap }) | Select-Object -First 1).Value }
$NonPublic = [System.Reflection.BindingFlags]'NonPublic,Instance'
$NonPublicStatic = [System.Reflection.BindingFlags]'NonPublic,Static'
$Details = [UnifiedDirectoryManager.ViewModels.UserDetailsViewModel]
$Fake = [UnifiedDirectoryManager.TestSupport.FakeDirectoryService]

$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ("udm-userforms-test-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
$store = [UnifiedDirectoryManager.Services.TemplateStore]::new((Join-Path $tmp 'templates'))
$settingsStore = [UnifiedDirectoryManager.Services.SettingsStore]::new((Join-Path $tmp 'settings'))

# Warehouse: a template whose defaults fill the details, one with a token.
$wh = New-Object UnifiedDirectoryManager.Models.UserTemplate; $wh.Name = 'Warehouse'
foreach ($kv in @{ title = 'Picker'; department = 'Warehouse'; company = 'LaCrosse'; physicalDeliveryOfficeName = 'Portland DC';
                   description = 'Warehouse staff ({first})'; c = 'US'; co = 'United States'; countryCode = '840';
                   sAMAccountName = '{first}.{last}'; displayName = '{first} {last}'; mail = '{sam}@contoso.com' }.GetEnumerator()) {
    $wh.AttributeDefaults[$kv.Key] = $kv.Value
}
$wh.ProxyAddressPatterns.Add('SMTP:{sam}@contoso.com'); $wh.ProxyAddressPatterns.Add('smtp:{sam}@danner.com')
$store.Save($wh, $null)
$office = New-Object UnifiedDirectoryManager.Models.UserTemplate; $office.Name = 'Office'
$office.AttributeDefaults['title'] = 'Coordinator'; $office.AttributeDefaults['company'] = 'Danner'
$store.Save($office, $null)

function NewUserVm() {
    $graph = New-Object UnifiedDirectoryManager.TestSupport.InertGraphService
    $exchange = New-Object UnifiedDirectoryManager.TestSupport.InertExchangeService
    $cloud = [UnifiedDirectoryManager.Services.CloudProvisioningService]::new($graph, $exchange, [UnifiedDirectoryManager.Services.EntraSyncService]::new($null), $settingsStore)
    $vm = [UnifiedDirectoryManager.ViewModels.NewUserViewModel]::new((New-Object UnifiedDirectoryManager.TestSupport.FakeDirectoryService), $store,
        (New-Object UnifiedDirectoryManager.TestSupport.InertDialogService), $graph, $cloud, (New-Object UnifiedDirectoryManager.Services.AppSettings))
    $vm.ReloadTemplates()
    return $vm
}
function Choose($vm, [string]$name) { $vm.SelectedChoice = @($vm.Templates | Where-Object { $_.Label -eq $name })[0] }

try {

Write-Host "`n--- the shared details ---"
$d = $Details::new()
$d.JobTitle = 'Buyer'; $d.Company = 'LaCrosse'; $d.Description = '  Merchandising  '
$d.SelectedCountry = [UnifiedDirectoryManager.Services.Countries]::ByAlpha2('CA')
$a = $d.ToAttributes()
Check 'typed fields become attributes'                'Buyer|LaCrosse|Merchandising' "$($a['title'])|$($a['company'])|$($a['description'])"
Check '  the country as its three attributes'         'Canada|CA|124' "$($a['co'])|$($a['c'])|$($a['countryCode'])"
Check '  and an empty field is not written'           $false $a.ContainsKey('department')
$row = New-Object UnifiedDirectoryManager.ViewModels.TemplateAttributeRow; $row.LdapName = 'info'; $row.Value = 'ticket 42'
$d.ExtraAttributeRows.Add($row)
Check 'an other-attribute row is included'            'ticket 42' ($d.ToAttributes()['info'])
$d = $Details::new()
$d.ApplyDefaults((Dict @{ title = 'Picker'; company = 'LaCrosse' }))
Check 'a template''s defaults fill the fields'        'Picker|LaCrosse' "$($d.JobTitle)|$($d.Company)"
$d.JobTitle = 'Lead picker'
$d.ApplyDefaults((Dict @{ title = 'Coordinator'; company = 'Danner' }))
Check '  another template replaces what was not typed' 'Danner' $d.Company
Check '  but never what was'                          'Lead picker' $d.JobTitle
$d.ApplyDefaults($null)
Check 'no template clears what the template filled'   '' $d.Company
Check '  still keeping what was typed'                'Lead picker' $d.JobTitle
$d.Load((Dict @{ title = 'Analyst'; info = 'note'; employeeID = '7' }), $true, [string[]]@('employeeID'))
Check 'loading replaces the fields'                   'Analyst|' "$($d.JobTitle)|$($d.Company)"
Check '  and lists the rest as rows, minus the excluded' 'info' (@($d.ExtraAttributeRows | ForEach-Object { $_.LdapName }) -join ',')
$d = $Details::new(); $d.ApplyDefaults((Dict @{ title = 'Picker'; company = 'LaCrosse' }))
$d.Overlay((Dict @{ title = 'Cryptanalyst'; info = 'seen' }), $null)
Check 'an overlay sets only what it has'              'Cryptanalyst|LaCrosse' "$($d.JobTitle)|$($d.Company)"
Check '  and adds its other values as rows'           'info=seen' (@($d.ExtraAttributeRows | ForEach-Object { "$($_.LdapName)=$($_.Value)" }) -join ',')

Write-Host "`n--- the builder ---"
$B = [UnifiedDirectoryManager.Services.UserAttributeBuilder]
$owned = [string[]]@('company', 'description')
# PowerShell cannot set an init-only record property, so the inputs are built through C#.
Add-Type -ReferencedAssemblies @((Join-Path $debug 'UnifiedDirectoryManager.dll'), 'System.Collections', 'System.Runtime', 'netstandard') @'
using System.Collections.Generic;
using UnifiedDirectoryManager.Models;
using UnifiedDirectoryManager.Services;
public static class FormProbe {
    public static IReadOnlyDictionary<string, string> Build(UserTemplate t, string[] extraKeys, string[] extraValues, string[] owned) {
        var extras = new Dictionary<string, string>();
        for (int i = 0; i < extraKeys.Length; i++) extras[extraKeys[i]] = extraValues[i];
        return UserAttributeBuilder.Build(new UserAttributeBuilder.Input {
            Template = t, FirstName = "Jane", LastName = "Doe", UpnSuffix = "contoso.com",
            ExtraAttributes = extras, FormOwnedAttributes = owned }).Attributes;
    }
}
'@
$built = [FormProbe]::Build($wh, [string[]]@('company'), [string[]]@('Danner'), $owned)
Check 'a typed value beats the template'              'Danner' $built['company']
Check 'a form-owned field left empty is not refilled'  $false $built.ContainsKey('description')
Check '  but other template defaults still apply'     'Picker' $built['title']
$built = [FormProbe]::Build($wh, [string[]]@(), [string[]]@(), [string[]]@())
Check 'without a form, every default applies'         'Warehouse staff (Jane)' $built['description']
$built = [FormProbe]::Build($wh, [string[]]@('description'), [string[]]@('Started by {first}'), $owned)
Check 'a token in a typed value resolves'             'Started by Jane' $built['description']

Write-Host "`n--- New User ---"
$vm = NewUserVm
Choose $vm 'Warehouse'
Check 'a template''s details are shown, not hidden'   'Picker|Warehouse|LaCrosse|Portland DC|US' "$($vm.Details.JobTitle)|$($vm.Details.Department)|$($vm.Details.Company)|$($vm.Details.Office)|$($vm.Details.SelectedCountry.Alpha2)"
$vm.FirstName = 'Jane'; $vm.LastName = 'Doe'
Check 'the display name follows the template pattern'  'Jane Doe' $vm.DisplayName
$vm.Details.Company = 'Danner'
$vm.Details.Description = ''
$vm.DisplayName = 'Jane Doe (Warehouse)'
Pump
Check 'a changed company is what is written'          'Danner' (Preview $vm 'company')
Check 'a cleared description is not written'          $null (Preview $vm 'description')
Check 'the edited display name is written'            'Jane Doe (Warehouse)' (Preview $vm 'displayName')
Check '  and is the full name too'                    'Jane Doe (Warehouse)' (Preview $vm 'cn')
Check '  the untouched title comes from the template' 'Picker' (Preview $vm 'title')
$vm.LastName = 'Smith'
Check 'an edited display name stops following'        'Jane Doe (Warehouse)' $vm.DisplayName
Choose $vm 'Office'
Check 'switching template keeps what was typed'       'Danner' $vm.Details.Company
Check '  and takes the new template''s other values'  'Coordinator' $vm.Details.JobTitle
$vm2 = NewUserVm
Choose $vm2 ([UnifiedDirectoryManager.Services.TemplateChoice]::FromScratchLabel)
$vm2.FirstName = 'Ada'; $vm2.LastName = 'Lovelace'; $vm2.Details.JobTitle = 'Engineer'; $vm2.Details.Description = 'New hire'
Pump
Check 'from scratch, the same fields are written'     'Engineer|New hire' "$(Preview $vm2 'title')|$(Preview $vm2 'description')"

Write-Host "`n--- Bulk Create rows keep what the form holds ---"
$DS = [UnifiedDirectoryManager.Views.DialogService]
$map = $DS.GetMethod('MapRowFromNewUser', $NonPublicStatic)
$seed = $DS.GetMethod('SeedNewUserFromRow', $NonPublicStatic)
$vm = NewUserVm; Choose $vm 'Warehouse'
$vm.FirstName = 'Alan'; $vm.LastName = 'Turing'; $vm.Details.JobTitle = 'Cryptanalyst'; $vm.Details.Description = ''
$r = $map.Invoke($null, @($vm))
Check 'a title typed in Add user… reaches the row'    'Cryptanalyst' $r.AttributeOverrides['title']
Check '  the details are the form''s'                 $true $r.FormOwnedAttributes.Contains('description')
$withTpl = [FormProbe]::Build($wh, [string[]]@('title'), [string[]]@('Cryptanalyst'), [string[]]@($r.FormOwnedAttributes))
Check '  so a description cleared there stays cleared' $false $withTpl.ContainsKey('description')
$imported = [UnifiedDirectoryManager.ViewModels.BulkCreateRowViewModel]::new()
$imported.FirstName = 'Grace'; $imported.LastName = 'Hopper'
$imported.AttributeOverrides['physicalDeliveryOfficeName'] = 'Building 2'; $imported.AttributeOverrides['info'] = 'CSV note'
$vm3 = NewUserVm; Choose $vm3 'Warehouse'
[void]$seed.Invoke($null, @($vm3, $imported))
Check 'editing a row shows its details over the template' 'Building 2|Picker' "$($vm3.Details.Office)|$($vm3.Details.JobTitle)"
Check '  and its other attributes as rows'            'info=CSV note' (@($vm3.Details.ExtraAttributeRows | ForEach-Object { "$($_.LdapName)=$($_.Value)" }) -join ',')
$back = $map.Invoke($null, @($vm3))
Check '  which survive saving it back'                'Building 2|CSV note' "$($back.AttributeOverrides['physicalDeliveryOfficeName'])|$($back.AttributeOverrides['info'])"

Write-Host "`n--- Copy User ---"
$SRC = 'CN=Pat Source,OU=Staff,DC=contoso,DC=net'
$f = New-Object UnifiedDirectoryManager.TestSupport.FakeDirectoryService
$f.Objects[$SRC] = [UnifiedDirectoryManager.Models.AdAttribute[]]@(
    $Fake::Attr('title', 'Buyer'), $Fake::Attr('department', 'Merchandising'), $Fake::Attr('company', 'LaCrosse'),
    $Fake::Attr('physicalDeliveryOfficeName', 'HQ'), $Fake::Attr('streetAddress', '1 Main St'), $Fake::Attr('l', 'Portland'),
    $Fake::Attr('st', 'OR'), $Fake::Attr('postalCode', '97201'), $Fake::Attr('c', 'US'), $Fake::Attr('co', 'United States'),
    $Fake::Attr('telephoneNumber', '+1 555 0100'), $Fake::Attr('description', 'Pat''s own note'),
    $Fake::Attr('userPrincipalName', 'pat.source@contoso.com'))
$graph = New-Object UnifiedDirectoryManager.TestSupport.InertGraphService
$exchange = New-Object UnifiedDirectoryManager.TestSupport.InertExchangeService
$cloud = [UnifiedDirectoryManager.Services.CloudProvisioningService]::new($graph, $exchange, [UnifiedDirectoryManager.Services.EntraSyncService]::new($null), $settingsStore)
$settings = New-Object UnifiedDirectoryManager.Services.AppSettings; $settings.DefaultTemplateName = 'Warehouse'
$cu = [UnifiedDirectoryManager.ViewModels.CopyUserViewModel]::new($f, $store, (New-Object UnifiedDirectoryManager.TestSupport.InertDialogService), $graph, $cloud, $settings, $SRC)
[void](Run ($cu.LoadAsync()))
Check 'Copy User copies what a colleague shares'      'Buyer|Merchandising|LaCrosse|HQ|1 Main St|US' "$($cu.Details.JobTitle)|$($cu.Details.Department)|$($cu.Details.Company)|$($cu.Details.Office)|$($cu.Details.Street)|$($cu.Details.SelectedCountry.Alpha2)"
Check '  not what belongs to the person'              '|' "$($cu.Details.Telephone)|$($cu.Details.Description)"
$cu.FirstName = 'Jane'; $cu.LastName = 'Doe'
$cu.Details.Description = 'Buyer, footwear'; $cu.Details.Telephone = '+1 555 0199'
$attrs = $cu.GetType().GetMethod('BuildAttributes', $NonPublic).Invoke($cu, @())
Check 'a typed description and phone are written'     'Buyer, footwear|+1 555 0199' "$($attrs['description'])|$($attrs['telephoneNumber'])"
Check '  with the copied company'                     'LaCrosse' $attrs['company']
Check 'Copy User suggests the template''s proxies'    'SMTP:jane.doe@contoso.com;smtp:jane.doe@danner.com' (($cu.ProxyAddressesText -split "`r?`n") -join ';')
$extra = New-Object UnifiedDirectoryManager.ViewModels.TemplateAttributeRow; $extra.LdapName = 'sAMAccountName'; $extra.Value = 'hijack'
$cu.Details.ExtraAttributeRows.Add($extra)
$attrs = $cu.GetType().GetMethod('BuildAttributes', $NonPublic).Invoke($cu, @())
Check 'a row cannot override the derived logon name'  'jane.doe' $attrs['sAMAccountName']

Write-Host "`n--- the template editor ---"
$dlg = New-Object UnifiedDirectoryManager.TestSupport.InertDialogService
$editor = [UnifiedDirectoryManager.ViewModels.TemplateEditorViewModel]::new($store, $dlg, $settingsStore, (New-Object UnifiedDirectoryManager.Services.AppSettings))
$editor.SelectedTemplate = @($editor.Templates | Where-Object Name -eq 'Warehouse')[0]
Check 'the editor shows a template''s details'        'Picker|LaCrosse|Warehouse staff ({first})|US' "$($editor.Details.JobTitle)|$($editor.Details.Company)|$($editor.Details.Description)|$($editor.Details.SelectedCountry.Alpha2)"
Check '  and its naming patterns in their own boxes'  '{first}.{last}|{first} {last}' "$($editor.SamPattern)|$($editor.DisplayPattern)"
Check '  not as rows'                                 0 $editor.Details.ExtraAttributeRows.Count
$editor.Details.Telephone = '+1 555 0000'
$editor.SamPattern = '{firstInitial}{last}'
$editor.SaveCommand.Execute($null)
$saved = @($store.LoadAll() | Where-Object Name -eq 'Warehouse')[0]
Check 'saving keeps every default'                    'Picker|LaCrosse|+1 555 0000|US|840' "$($saved.AttributeDefaults['title'])|$($saved.AttributeDefaults['company'])|$($saved.AttributeDefaults['telephoneNumber'])|$($saved.AttributeDefaults['c'])|$($saved.AttributeDefaults['countryCode'])"
Check '  and the patterns'                            '{firstInitial}{last}|{first} {last}|{sam}@contoso.com' "$($saved.AttributeDefaults['sAMAccountName'])|$($saved.AttributeDefaults['displayName'])|$($saved.AttributeDefaults['mail'])"
$editor.NewTemplateCommand.Execute($null)
Check 'a new template starts with the usual patterns' '{first}.{last}|{first} {last}|' "$($editor.SamPattern)|$($editor.DisplayPattern)|$($editor.Details.Company)"

Write-Host "`n--- a user's logon name is at most 20 characters ---"
# AD refuses a longer one only when the account is written; each creating form now refuses it first, and says
# why. "christopher.vanderberg" is what {first}.{last} makes of a perfectly ordinary name: 22 characters.
# Its own template: an earlier check saved Warehouse with a shorter {firstInitial}{last} pattern.
$plainTpl = New-Object UnifiedDirectoryManager.Models.UserTemplate; $plainTpl.Name = 'Plain'
$plainTpl.AttributeDefaults['sAMAccountName'] = '{first}.{last}'; $store.Save($plainTpl, $null)
$long = NewUserVm; Choose $long 'Plain'
$long.FirstName = 'Christopher'; $long.LastName = 'Vanderberg'; $long.TargetOu = 'OU=Staff,DC=contoso,DC=net'
Pump
Check 'New User says so as the name is typed'             $true ($long.SamProblem -like '*christopher.vanderberg*22 characters*at most 20*')
$err = $null
Check '  will not add it to a batch'                      $false ($long.ValidateForCapture([ref]$err))
Check '  saying why'                                      $true ([string]$err -like '*at most 20*')
[void](Run ($long.CreateCommand.ExecuteAsync($null)))
Check '  and will not create it'                          $true ($long.Status -like '*at most 20*')
$long.SamOverride = 'cvanderberg'; Pump
Check 'a shorter override clears it'                      '' $long.SamProblem
Check '  and the user can be added to a batch again'      $true ($long.ValidateForCapture([ref]$err))
$cuLong = [UnifiedDirectoryManager.ViewModels.CopyUserViewModel]::new($f, $store, (New-Object UnifiedDirectoryManager.TestSupport.InertDialogService), $graph, $cloud, $settings, $SRC)
[void](Run ($cuLong.LoadAsync()))
$cuLong.SelectedNamingChoice = @($cuLong.NamingTemplates | Where-Object { $_.Label -eq 'Plain' })[0]
$cuLong.FirstName = 'Christopher'; $cuLong.LastName = 'Vanderberg'
Check 'Copy User says so under the box'                   $true ($cuLong.SamProblem -like '*22 characters*at most 20*')
[void](Run ($cuLong.CreateCommand.ExecuteAsync($null)))
Check '  and Copy User will not create it'                $true ($cuLong.Status -like '*at most 20*')
$cuLong.SamAccountName = 'cvanderberg'
Check '  until a shorter one is typed'                    '' $cuLong.SamProblem
$bulkDlg = New-Object UnifiedDirectoryManager.TestSupport.InertDialogService; $bulkDlg.RecordAlerts = $true
$bulkDir = New-Object UnifiedDirectoryManager.TestSupport.FakeDirectoryService
# No creator or importer: a batch that got past validation would fail on the missing creator, not create anyone.
$bulk = [UnifiedDirectoryManager.ViewModels.BulkCreateUsersViewModel]::new($bulkDir, $store, $bulkDlg,
    (New-Object UnifiedDirectoryManager.TestSupport.InertGraphService), $null, $null, (New-Object UnifiedDirectoryManager.Services.AppSettings))
$bulk.SelectedTemplate = @($bulk.Templates | Where-Object Name -eq 'Plain')[0]
$bulk.TargetOu = 'OU=Staff,DC=contoso,DC=net'
$longRow = [UnifiedDirectoryManager.ViewModels.BulkCreateRowViewModel]::new(); $longRow.FirstName = 'Christopher'; $longRow.LastName = 'Vanderberg'
$okRow = [UnifiedDirectoryManager.ViewModels.BulkCreateRowViewModel]::new(); $okRow.FirstName = 'Ada'; $okRow.LastName = 'Lovelace'
$bulk.Rows.Add($longRow); $bulk.Rows.Add($okRow)
[void](Run ($bulk.RunCommand.ExecuteAsync($null)))
$said = (@($bulkDlg.Alerts | ForEach-Object { $_.Item2 }) -join ' ')
Check 'Bulk Create refuses the batch, naming the row'     $true ($said -like '*Row 1 (christopher.vanderberg)*22 characters*at most 20*')
Check '  and not the row that is fine'                    $false ($said -like '*Row 2*')
Check '  before writing anything'                         0 $bulkDir.Writes.Count

Write-Host "`n--- every form shows the same fields ---"
$app = [UnifiedDirectoryManager.App]::new(); $app.ShutdownMode = 'OnExplicitShutdown'; $app.InitializeComponent()
$V = [System.Windows.Visibility]
$boxes = 'JobTitleBox', 'DepartmentBox', 'CompanyBox', 'OfficeBox', 'TelephoneBox', 'DescriptionBox', 'StreetBox', 'CityBox', 'StateBox', 'PostalCodeBox', 'CountryBox', 'AddAttributeButton'
function Fields($window) {
    $window.Left = -4000; $window.ShowActivated = $false; $window.Show()
    for ($i = 0; $i -lt 10; $i++) { Pump }
    $ctl = $window.FindName('DetailsFields')
    if ($null -eq $ctl) { return '<no details control>' }
    $shown = @($boxes | Where-Object { $b = $ctl.FindName($_); $null -ne $b -and $b.IsVisible })
    $window.Close(); Pump
    return ($shown -join ',')
}
$all = $boxes -join ','
$nu = NewUserVm; Choose $nu 'Warehouse'
Check 'New User, with a template'                     $all (Fields ([UnifiedDirectoryManager.Views.Dialogs.NewUserWindow]::new() | ForEach-Object { $_.DataContext = $nu; $_ }))
# The logon-name problem shows under the box while it applies, and goes when it does not.
$nuLong = NewUserVm; Choose $nuLong 'Plain'; $nuLong.FirstName = 'Christopher'; $nuLong.LastName = 'Vanderberg'
$wl = [UnifiedDirectoryManager.Views.Dialogs.NewUserWindow]::new(); $wl.DataContext = $nuLong; $wl.Left = -4000; $wl.ShowActivated = $false; $wl.Show()
for ($i = 0; $i -lt 10; $i++) { Pump }
Check 'New User shows the logon-name problem under the box' $V::Visible $wl.FindName('SamProblemText').Visibility
$nuLong.SamOverride = 'cvanderberg'; Pump; Pump
Check '  and hides it once it is fixed'                    $V::Collapsed $wl.FindName('SamProblemText').Visibility
$wl.Close(); Pump
$nu2 = NewUserVm; Choose $nu2 ([UnifiedDirectoryManager.Services.TemplateChoice]::FromScratchLabel)
Check 'New User, from scratch'                        $all (Fields ([UnifiedDirectoryManager.Views.Dialogs.NewUserWindow]::new() | ForEach-Object { $_.DataContext = $nu2; $_ }))
Check 'Copy User'                                     $all (Fields ([UnifiedDirectoryManager.Views.Dialogs.CopyUserWindow]::new() | ForEach-Object { $_.DataContext = $cu; $_ }))
Check 'the template editor'                           $all (Fields ([UnifiedDirectoryManager.Views.Dialogs.TemplateEditorWindow]::new() | ForEach-Object { $_.DataContext = $editor; $_ }))

# Picking an attribute in an "Other attributes" row must name it. The picker's value path pointed at a property
# the catalogue entries do not have, so a pick could not set the row's attribute.
$dv = $Details::new()
$ctl = [UnifiedDirectoryManager.Views.Controls.UserDetailsFields]::new(); $ctl.DataContext = $dv
$host1 = [System.Windows.Window]::new(); $host1.Content = $ctl; $host1.Left = -4000; $host1.ShowActivated = $false; $host1.Show(); Pump
$dv.AddExtraAttributeCommand.Execute($null); for ($i = 0; $i -lt 5; $i++) { Pump }
$items = $ctl.FindName('ExtraRows')
$container = $items.ItemContainerGenerator.ContainerFromIndex(0)
$combo = $null
if ($null -ne $container) {
    $queue = [System.Collections.Generic.Queue[System.Windows.DependencyObject]]::new(); $queue.Enqueue($container)
    while ($queue.Count -gt 0 -and $null -eq $combo) {
        $n = $queue.Dequeue()
        if ($n -is [System.Windows.Controls.ComboBox]) { $combo = $n; break }
        for ($i = 0; $i -lt [System.Windows.Media.VisualTreeHelper]::GetChildrenCount($n); $i++) { $queue.Enqueue([System.Windows.Media.VisualTreeHelper]::GetChild($n, $i)) }
    }
}
$notes = @($dv.ExtraAttributeRows[0].Attributes | Where-Object { $_.LdapName -eq 'info' })[0]
if ($null -ne $combo) { $combo.SelectedItem = $notes; Pump }
Check 'picking Notes in a row names it info'          'info' (Safe { $dv.ExtraAttributeRows[0].LdapName })
$host1.Close(); Pump

}
finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}

Write-Host ""
Write-Host "pass=$pass fail=$fail"
if ($fail -gt 0) { exit 1 }
