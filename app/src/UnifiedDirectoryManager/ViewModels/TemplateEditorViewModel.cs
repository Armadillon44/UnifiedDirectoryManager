using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnifiedDirectoryManager.Models;
using UnifiedDirectoryManager.Services;

namespace UnifiedDirectoryManager.ViewModels;

/// <summary>One attribute-default row in the template editor (friendly attribute + value/token).</summary>
public partial class TemplateAttributeRow : ObservableObject
{
    [ObservableProperty] private string _ldapName = "title";
    [ObservableProperty] private string _value = string.Empty;

    public IReadOnlyList<AttributeMeta> Attributes { get; } =
        AttributeCatalog.All.Where(a => !a.IsReadOnly && !a.IsDnValued)
                            .OrderBy(a => a.Friendly, StringComparer.CurrentCultureIgnoreCase).ToList();
}

/// <summary>Create / save / recall / edit / delete new-user templates.</summary>
public partial class TemplateEditorViewModel : ObservableObject
{
    private readonly ITemplateStore _store;
    private readonly IDialogService _dialogs;
    private readonly ISettingsStore _settingsStore;
    private readonly AppSettings _settings;
    private string? _originalName;

    public ObservableCollection<UserTemplate> Templates { get; } = new();
    /// <summary>
    /// The defaults a new user gets: the same detail fields as New User and Copy User (one shared control), with
    /// "Other attributes" rows for anything else. Tokens are allowed in every value.
    /// </summary>
    public UserDetailsViewModel Details { get; } = new();

    /// <summary>
    /// Everything New User can open on: “no template” first, then every saved template.
    /// </summary>
    /// <remarks>
    /// A second list beside <see cref="Templates"/> because the two answer different questions — that one
    /// is “which am I editing”, this one is “which do the windows start on” — and because the default can
    /// be from-scratch, which is not a template and so is not in the editable list.
    /// </remarks>
    public ObservableCollection<TemplateChoice> DefaultChoices { get; } = new();

    /// <summary>One combined bucket of groups spanning on-prem AD, Entra ID (Graph), and Exchange Online
    /// distribution groups. Split back into the template's typed lists (by <see cref="GroupRef.Channel"/>) on save.</summary>
    public ObservableCollection<GroupRef> Groups { get; } = new();

    [ObservableProperty] private UserTemplate? _selectedTemplate;
    [ObservableProperty] private TemplateChoice? _selectedDefaultChoice;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _description = string.Empty;
    [ObservableProperty] private string _targetOu = string.Empty;
    [ObservableProperty] private string _upnSuffix = string.Empty;
    [ObservableProperty] private bool _enabledByDefault = true;
    [ObservableProperty] private bool _mustChangePassword;
    [ObservableProperty] private string _status = string.Empty;
    [ObservableProperty] private string _defaultStatus = string.Empty;

    // Set while DefaultChoices is rebuilt, so re-selecting the same default during a reload does not
    // write the settings file again or flash “Saved” at an operator who changed nothing.
    private bool _loadingDefault;
    [ObservableProperty] private string _managerDisplay = "(none)";
    private string? _managerDn; // template default manager DN (null = none)

    // The naming patterns, email, UPN and proxy addresses have dedicated fields (token-supported).
    [ObservableProperty] private string _samPattern = string.Empty;
    [ObservableProperty] private string _displayPattern = string.Empty;
    [ObservableProperty] private string _email = string.Empty;
    [ObservableProperty] private string _upn = string.Empty;
    [ObservableProperty] private string _proxyAddressesText = string.Empty;

    // Attributes with dedicated fields of the editor's own, so never shown (or saved) as "Other attributes" rows.
    private static readonly string[] PatternLdap = { "sAMAccountName", "displayName", "mail", "userPrincipalName", "proxyAddresses", "manager" };

    public string TemplatesDirectory => _store.TemplatesDirectory;

    public TemplateEditorViewModel(
        ITemplateStore store, IDialogService dialogs, ISettingsStore settingsStore, AppSettings settings)
    {
        _store = store;
        _dialogs = dialogs;
        _settingsStore = settingsStore;
        _settings = settings;
        ReloadTemplates();
        // Guard the initial form setup so it isn't seen as an unsaved-changes "switch".
        _loadingForm = true;
        try { NewTemplate(); }
        finally { _loadingForm = false; }
    }

    // Guards/dirty-tracking so switching templates doesn't silently lose unsaved edits.
    private bool _loadingForm;
    private string _cleanSnapshot = string.Empty;

    private string Snapshot() => System.Text.Json.JsonSerializer.Serialize(BuildTemplate());
    private void MarkClean() => _cleanSnapshot = Snapshot();
    private bool IsDirty() => !_loadingForm && Snapshot() != _cleanSnapshot;

    partial void OnSelectedTemplateChanged(UserTemplate? value)
    {
        if (_loadingForm) return; // we're populating the form ourselves — not a user-driven switch

        // The form still holds the PREVIOUSLY loaded template's edits here. Offer to save them before
        // replacing the form, so switching templates never silently discards work.
        if (IsDirty())
        {
            var save = _dialogs.Confirm("Unsaved template changes",
                $"You have unsaved changes to “{Name}”. Save them before switching?",
                new[] { "OK saves your changes; Cancel discards them." });
            var targetName = value?.Name;
            if (save)
            {
                try { _store.Save(BuildTemplate(), _originalName); }
                catch (Exception ex) { Status = "Save failed: " + ex.Message; }
            }
            // Refresh the in-memory list from disk (so the saved item — or the discard — is reflected),
            // then re-point to the same new selection by name without re-entering this handler.
            _loadingForm = true;
            try
            {
                Templates.Clear();
                foreach (var t in _store.LoadAll()) Templates.Add(t);
                value = targetName is null ? null : Templates.FirstOrDefault(t => t.Name == targetName);
                SelectedTemplate = value;
            }
            finally { _loadingForm = false; }
        }

        if (value is null) return; // cleared (e.g. New) — NewTemplate populates + marks clean

        _loadingForm = true;
        try { LoadFields(value); MarkClean(); }
        finally { _loadingForm = false; }
    }

    /// <summary>
    /// The group GUIDs of the template being edited. The form shows group DNs only, and a save rebuilds the
    /// template from the form, so these are carried across separately or every save would lose them.
    /// </summary>
    private IReadOnlyDictionary<string, string> _loadedGroupGuids = new Dictionary<string, string>();

    /// <summary>The loaded default manager and its GUID, carried across a save for the same reason.</summary>
    private string? _loadedManagerDn;
    private string? _loadedManagerGuid;

    /// <summary>Populates the editor fields from a template (call inside the <see cref="_loadingForm"/> guard).</summary>
    private void LoadFields(UserTemplate value)
    {
        _originalName = value.Name;
        _loadedGroupGuids = new Dictionary<string, string>(value.GroupGuids, StringComparer.OrdinalIgnoreCase);
        _loadedManagerDn = value.AttributeDefaults.TryGetValue("manager", out var loadedMgr) ? loadedMgr : null;
        _loadedManagerGuid = value.ManagerGuid;
        Name = value.Name;
        Description = value.Description;
        TargetOu = value.TargetOu;
        UpnSuffix = value.UpnSuffix;
        EnabledByDefault = value.EnabledByDefault;
        MustChangePassword = value.MustChangePasswordAtNextLogon;
        _managerDn = value.AttributeDefaults.TryGetValue("manager", out var mgr) && !string.IsNullOrWhiteSpace(mgr) ? mgr : null;
        ManagerDisplay = _managerDn is null ? "(none)" : NameResolver.RdnFallback(_managerDn);

        // The details and any other default go to the shared fields; the patterns have their own.
        Details.Load(value.AttributeDefaults, extrasAsRows: true, notRows: PatternLdap);

        // Dedicated fields.
        SamPattern = value.AttributeDefaults.TryGetValue("sAMAccountName", out var samPattern) ? samPattern : string.Empty;
        DisplayPattern = value.AttributeDefaults.TryGetValue("displayName", out var displayPattern) ? displayPattern : string.Empty;
        Email = value.AttributeDefaults.TryGetValue("mail", out var mail) ? mail : string.Empty;
        Upn = value.AttributeDefaults.TryGetValue("userPrincipalName", out var upn) ? upn : string.Empty;
        ProxyAddressesText = string.Join(Environment.NewLine, value.ProxyAddressPatterns);


        // Combine the template's three typed group lists into the one editable bucket.
        Groups.Clear();
        foreach (var dn in value.GroupDns)
            Groups.Add(new GroupRef(GroupChannel.OnPremAd, NameResolver.RdnFallback(dn), dn, null, null, DirectoryService.ParentDn(dn)));
        foreach (var g in value.CloudGroups)
            Groups.Add(new GroupRef(GroupChannel.EntraGraph, g.Name, null, g.Id, null, "Entra ID group"));
        foreach (var g in value.DistributionGroups)
            Groups.Add(new GroupRef(GroupChannel.ExchangeOnline, g.Name, null, string.IsNullOrWhiteSpace(g.Id) ? null : g.Id, g.Smtp, "Distribution group"));
    }

    [RelayCommand]
    private void NewTemplate()
    {
        // Clearing the selection first lets OnSelectedTemplateChanged offer to save the current edits
        // (it still sees the old _originalName) before we reset the form to defaults.
        SelectedTemplate = null;
        _originalName = null;
        Name = "New template";
        Description = string.Empty;
        TargetOu = string.Empty;
        UpnSuffix = string.Empty;
        EnabledByDefault = true;
        MustChangePassword = false;
        Details.Clear();
        SamPattern = "{first}.{last}";
        DisplayPattern = "{first} {last}";
        Groups.Clear();
        _loadedGroupGuids = new Dictionary<string, string>(); // nothing carries over from the previous template
        _loadedManagerDn = _loadedManagerGuid = null;
        _managerDn = null;
        ManagerDisplay = "(none)";
        Email = "{sam}@lacrossefootwear.com";
        Upn = "{sam}@{upnSuffix}";
        ProxyAddressesText = "SMTP:{sam}@lacrossefootwear.com" + Environment.NewLine + "smtp:{sam}@danner.com";
        MarkClean(); // a fresh template starts clean
    }

    [RelayCommand]
    private void Clone()
    {
        // Duplicate the current editor contents as a brand-new, unsaved template.
        _loadingForm = true;
        try { SelectedTemplate = null; } // drop the list selection without prompting/reloading
        finally { _loadingForm = false; }
        _originalName = null;             // Save will create a new template
        if (!Name.StartsWith("Copy of ", StringComparison.OrdinalIgnoreCase)) Name = "Copy of " + Name;
        Status = "Cloned — edit if needed, then Save to create the copy.";
        // Intentionally left dirty (no MarkClean) so switching away offers to save the clone.
    }

    [RelayCommand]
    private void BrowseOu()
    {
        var dn = _dialogs.PickContainer(TargetOu);
        if (dn is not null) TargetOu = dn;
    }


    [RelayCommand]
    private void PickGroups()
    {
        // One picker spans on-prem AD, Entra ID (Graph), and Exchange Online distribution groups.
        var picked = _dialogs.PickGroupsHybrid("Template groups (on-prem + cloud + Exchange)");
        if (picked is null) return;
        foreach (var g in picked)
            if (Groups.All(x => !string.Equals(x.Key, g.Key, StringComparison.OrdinalIgnoreCase)))
                Groups.Add(g);
    }

    [RelayCommand] private void RemoveGroup(GroupRef? row) { if (row is not null) Groups.Remove(row); }

    [RelayCommand]
    private void PickManager()
    {
        var picked = _dialogs.PickObjects("Select template manager", AdObjectType.User, multiSelect: false);
        if (picked is null || picked.Count == 0) return;
        _managerDn = picked[0].DistinguishedName;
        ManagerDisplay = picked[0].Name;
    }

    [RelayCommand]
    private void ClearManager()
    {
        _managerDn = null;
        ManagerDisplay = "(none)";
    }

    [RelayCommand]
    private void Save()
    {
        if (string.IsNullOrWhiteSpace(Name)) { Status = "Template name is required."; return; }
        var template = BuildTemplate();
        try
        {
            _store.Save(template, _originalName);
            _originalName = template.Name;
            ReloadTemplates();
            // Re-point to the saved item and mark the form clean WITHOUT re-entering the dirty prompt.
            _loadingForm = true;
            try
            {
                SelectedTemplate = Templates.FirstOrDefault(t => t.Name == template.Name);
                MarkClean();
            }
            finally { _loadingForm = false; }
            Status = $"Saved “{template.Name}”.";
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    [RelayCommand]
    private void Delete()
    {
        if (string.IsNullOrWhiteSpace(_originalName)) { Status = "Nothing to delete."; return; }
        if (!_dialogs.Confirm("Delete template", $"Delete template “{_originalName}”?", new[] { _originalName! })) return;
        try
        {
            _store.Delete(_originalName!);
            MarkClean(); // discard any edits to the just-deleted template so New doesn't offer to re-save it
            ReloadTemplates();
            NewTemplate();
            Status = "Template deleted.";
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    [RelayCommand]
    private void Export()
    {
        if (string.IsNullOrWhiteSpace(Name)) { Status = "Give the template a name before exporting."; return; }
        var template = BuildTemplate();
        var path = _dialogs.PromptSaveFile("Template files (*.json)|*.json|All files (*.*)|*.*", Name + ".json");
        if (path is null) return;
        try
        {
            _store.ExportTo(template, path);
            Status = $"Exported to {path}.";
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    [RelayCommand]
    private void Import()
    {
        var path = _dialogs.PromptOpenFile("Template files (*.json)|*.json|All files (*.*)|*.*");
        if (path is null) return;
        try
        {
            var imported = _store.ImportFrom(path);
            // Avoid clobbering an existing template silently.
            if (Templates.Any(t => string.Equals(t.Name, imported.Name, StringComparison.OrdinalIgnoreCase))
                && !_dialogs.Confirm("Import template", $"A template named “{imported.Name}” already exists. Overwrite it?", new[] { imported.Name }))
                return;

            _store.Save(imported, originalName: null);
            ReloadTemplates();
            SelectedTemplate = Templates.FirstOrDefault(t => t.Name == imported.Name);
            Status = $"Imported “{imported.Name}”.";
        }
        catch (Exception ex) { Status = "Import failed: " + ex.Message; }
    }

    private UserTemplate BuildTemplate()
    {
        var template = new UserTemplate
        {
            Name = Name.Trim(),
            Description = Description,
            TargetOu = TargetOu.Trim(),
            UpnSuffix = UpnSuffix.Trim(),
            EnabledByDefault = EnabledByDefault,
            MustChangePasswordAtNextLogon = MustChangePassword,
            // Split the one combined bucket back into the template's typed lists by apply channel.
            GroupDns = Groups.Where(g => g.Channel == GroupChannel.OnPremAd && g.Dn is not null)
                             .Select(g => g.Dn!).ToList(),
            CloudGroups = Groups.Where(g => g.Channel == GroupChannel.EntraGraph && g.CloudId is not null)
                                .Select(g => new CloudGroupRef { Id = g.CloudId!, Name = g.Name }).ToList(),
            DistributionGroups = Groups.Where(g => g.Channel == GroupChannel.ExchangeOnline)
                                       .Select(g => new DistributionGroupRef { Id = g.CloudId ?? string.Empty, Name = g.Name, Smtp = g.Smtp ?? string.Empty }).ToList(),
        };
        // Groups added in this session have no GUID yet; the sweep after the editor closes fills them in.
        template.GroupGuids = GroupLinks.Carry(_loadedGroupGuids, template.GroupDns);
        // The details (country as its three attributes) and the "Other attributes" rows.
        foreach (var (ldap, value) in Details.ToAttributes())
            if (!PatternLdap.Contains(ldap, StringComparer.OrdinalIgnoreCase)) template.AttributeDefaults[ldap] = value;

        // Naming patterns (token-supported).
        if (!string.IsNullOrWhiteSpace(SamPattern)) template.AttributeDefaults["sAMAccountName"] = SamPattern.Trim();
        if (!string.IsNullOrWhiteSpace(DisplayPattern)) template.AttributeDefaults["displayName"] = DisplayPattern.Trim();

        // Email / UPN (token-supported).
        if (!string.IsNullOrWhiteSpace(Email)) template.AttributeDefaults["mail"] = Email.Trim();
        if (!string.IsNullOrWhiteSpace(Upn)) template.AttributeDefaults["userPrincipalName"] = Upn.Trim();

        // Manager (DN) — a fixed default applied to every user created from this template.
        if (!string.IsNullOrWhiteSpace(_managerDn)) template.AttributeDefaults["manager"] = _managerDn;
        // The GUID belongs to the manager it was learnt for. A newly picked manager gets one from the sweep that
        // runs when the editor closes.
        template.ManagerGuid = !string.IsNullOrWhiteSpace(_managerDn)
                               && string.Equals(_managerDn, _loadedManagerDn, StringComparison.OrdinalIgnoreCase)
            ? _loadedManagerGuid : null;

        // Proxy addresses (token-supported, one per line).
        template.ProxyAddressPatterns = ProxyAddressesText
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        return template;
    }

    private void ReloadTemplates()
    {
        // Guard so the Clear()-driven selection change doesn't re-enter OnSelectedTemplateChanged (which,
        // when the form is dirty, would run its own reload and leave the list with duplicate entries).
        var wasLoading = _loadingForm;
        _loadingForm = true;
        try
        {
            Templates.Clear();
            foreach (var t in _store.LoadAll()) Templates.Add(t);
        }
        finally { _loadingForm = wasLoading; }

        RebuildDefaultChoices();
    }

    /// <summary>
    /// Rebuilds the default picker and re-selects the stored default.
    /// </summary>
    /// <remarks>
    /// A default naming a template that has since been renamed or deleted shows the template the windows
    /// would actually fall back to, not a blank box and not “no template” — the picker's whole job is to
    /// say where they open. The setting itself is left alone rather than quietly rewritten: an operator
    /// who renames a template and renames it back should not have lost their default in between.
    /// </remarks>
    private void RebuildDefaultChoices()
    {
        _loadingDefault = true;
        try
        {
            DefaultChoices.Clear();
            DefaultChoices.Add(new TemplateChoice(null));
            foreach (var t in Templates) DefaultChoices.Add(new TemplateChoice(t));
            // Resolve, not MatchDefault: this is the same call New User makes as it opens, so the
            // picker cannot disagree with the windows it configures. It matters when the stored
            // default names a template that has since been renamed -- MatchDefault alone returns null
            // there, and showing the from-scratch row would claim a behaviour the windows do not have.
            SelectedDefaultChoice = TemplateChoice.Resolve(DefaultChoices, null, _settings.DefaultTemplateName);
            DefaultStatus = string.Empty;
        }
        finally { _loadingDefault = false; }
    }

    partial void OnSelectedDefaultChoiceChanged(TemplateChoice? value)
    {
        if (_loadingDefault || value is null) return;
        // Written the moment it changes rather than behind a Save button: there is one value, the
        // dropdown already shows what it is, and a Save for a single dropdown is a step to forget.
        _settings.DefaultTemplateName = value.SettingValue;
        try
        {
            _settingsStore.Save(_settings);
            DefaultStatus = value.IsFromScratch
                ? "New User will open with no template."
                : $"New User, Bulk Create and Copy user will open on “{value.Label}”.";
        }
        catch (Exception ex)
        {
            AppLog.Instance.Warn("Could not save the default template: " + ex.Message);
            DefaultStatus = "Could not save that: " + ex.Message;
        }
    }
}
