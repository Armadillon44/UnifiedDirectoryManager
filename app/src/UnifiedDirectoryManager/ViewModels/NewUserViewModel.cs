using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnifiedDirectoryManager.Models;
using UnifiedDirectoryManager.Services;

namespace UnifiedDirectoryManager.ViewModels;

/// <summary>A friendly-name/value pair shown in the new-user preview.</summary>
public sealed record PreviewRow(string Friendly, string LdapName, string Value);

/// <summary>
/// Template-driven new-user wizard: pick a template, enter per-user fields, preview the resolved
/// attributes (tokens like {first}.{last}), then create the user and add it to the template's groups.
/// </summary>
public partial class NewUserViewModel : ObservableObject
{
    private readonly IDirectoryService _directory;
    private readonly ITemplateStore _store;
    private readonly IDialogService _dialogs;
    private readonly IGraphService _graph;
    private readonly CloudProvisioningService _cloudProvisioning;
    private readonly AppSettings _settings;

    /// <summary>
    /// The dropdown entries: “start from scratch” first, then every saved template.
    /// </summary>
    /// <remarks>
    /// <see cref="TemplateChoice"/> rather than a nullable UserTemplate, because WPF cannot show a null
    /// selection — the closed combo renders blank — and because a null is indistinguishable from “not
    /// found” when the list is rebuilt. See the type for the whole story.
    /// </remarks>
    public ObservableCollection<TemplateChoice> Templates { get; } = new();

    /// <summary>The template behind the current choice, or null when building from scratch.</summary>
    public UserTemplate? SelectedTemplate => SelectedChoice?.Template;

    /// <summary>
    /// True when “start from scratch” is the current choice, which is what reveals the Details fields.
    /// </summary>
    /// <remarks>
    /// Keyed on the choice rather than on a null template, so that the moment during a list rebuild
    /// when nothing is selected does not read as from-scratch.
    /// </remarks>
    public bool IsFromScratch => SelectedChoice?.IsFromScratch == true;

    /// <summary>
    /// True once there is a password or access pass to capture, which is what reveals the panel that
    /// shows them. Both are shown once and held only in memory, so the panel is the last chance to copy.
    /// </summary>
    public bool HasSecrets => GeneratedPassword.Length > 0 || TapCode.Length > 0;

    // --- Details: organization, contact and address, plus any other attribute ------------------------
    /// <summary>
    /// The same detail fields every user-creating form has (<see cref="UserDetailsViewModel"/>). Prefilled from
    /// the template's defaults and editable whichever is chosen: they were hidden once a template was picked, so a
    /// title or description that differed from the template could not be set at all.
    /// </summary>
    public UserDetailsViewModel Details { get; } = new();

    /// <summary>The display name: what the template's pattern makes of the names, until it is edited.</summary>
    [ObservableProperty] private string _displayName = string.Empty;
    private string _lastDisplaySuggestion = string.Empty;

    /// <summary>
    /// What this form sets on top of the template: the details, and the display name. The details are
    /// form-owned (<see cref="UserAttributeBuilder.Input.FormOwnedAttributes"/>), so a field cleared here stays
    /// cleared rather than the template's default coming back unseen.
    /// </summary>
    private IReadOnlyDictionary<string, string> ExtraAttributes()
    {
        var extras = Details.ToAttributes();
        if (!string.IsNullOrWhiteSpace(DisplayName)) extras["displayName"] = DisplayName.Trim();
        return extras;
    }

    partial void OnDisplayNameChanged(string value) => RefreshPreview();

    /// <summary>
    /// Why the logon name the form would create is not allowed (a user's is at most 20 characters, with none of
    /// the characters AD forbids), or empty. Shown under the override box as the names are typed, and checked
    /// again before creating or adding to a batch: AD refuses such a name only at the write.
    /// </summary>
    [ObservableProperty] private string _samProblem = string.Empty;

    /// <summary>The problem with a would-be logon name, worded for this form; null when there is none.</summary>
    private static string? DescribeSamProblem(string? sam) =>
        string.IsNullOrEmpty(sam) || UserNaming.SamProblem(sam) is not { } problem
            ? null
            : $"“{sam}”: {problem} Type a shorter one in Logon name override.";
    public ObservableCollection<PreviewRow> Preview { get; } = new();

    /// <summary>Editable group memberships — auto-filled from the template, then the operator can add/remove.
    /// One unified picker feeds all three by channel: on-prem AD, Entra ID (Graph), and Exchange distribution.</summary>
    public ObservableCollection<TemplateCopyGroupRow> OnPremGroups { get; } = new();
    public ObservableCollection<TemplateCopyGroupRow> CloudGroups { get; } = new();
    public ObservableCollection<TemplateCopyGroupRow> DistributionGroups { get; } = new();

    /// <summary>Live progress lines for the create → sync → wait → add-cloud-groups sequence.</summary>
    public ObservableCollection<string> ProgressSteps { get; } = new();

    [ObservableProperty] private TemplateChoice? _selectedChoice;
    [ObservableProperty] private string _firstName = string.Empty;
    [ObservableProperty] private string _lastName = string.Empty;
    [ObservableProperty] private string _middleName = string.Empty;
    [ObservableProperty] private string _initials = string.Empty;
    [ObservableProperty] private string _employeeId = string.Empty;
    [ObservableProperty] private string _samOverride = string.Empty;
    [ObservableProperty] private string _password = string.Empty;
    [ObservableProperty] private string _generatedPassword = string.Empty;
    [ObservableProperty] private string _targetOu = string.Empty;
    [ObservableProperty] private string _upnSuffix = string.Empty;
    [ObservableProperty] private string _email = string.Empty;
    [ObservableProperty] private string _upn = string.Empty;
    [ObservableProperty] private string _proxyAddressesText = string.Empty;
    [ObservableProperty] private string _managerDisplay = "(none)";
    private string? _managerDn; // DN of the chosen manager (null = none)

    // Last auto-suggested values, so we only overwrite fields the user hasn't edited.
    private string _lastEmailSuggestion = string.Empty;
    private string _lastUpnSuggestion = string.Empty;
    private string _lastProxySuggestion = string.Empty;
    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private bool _mustChangePassword;
    [ObservableProperty] private string _status = string.Empty;
    [ObservableProperty] private bool _isBusy;

    // Once the on-prem account exists, the Create button is hidden so a second create can't be attempted.
    [ObservableProperty] private bool _canCreate = true;

    // Set when the post-create Entra Connect sync didn't complete, so the operator can re-attempt it.
    [ObservableProperty] private bool _canRetrySync;

    // Cloud + distribution groups still to be applied — captured for a sync retry after a failure.
    private IReadOnlyList<CloudGroupRef> _pendingCloudGroups = Array.Empty<CloudGroupRef>();
    private IReadOnlyList<DistributionGroupRef> _pendingDistributionGroups = Array.Empty<DistributionGroupRef>();

    // Post-create Entra Connect sync (optional; mandatory when the template has cloud groups).
    [ObservableProperty] private bool _runEntraSync;
    [ObservableProperty] private string _entraConnectServer = string.Empty;
    [ObservableProperty] private bool _showProgress;

    // Sync credentials: by default the current Windows user runs the remote sync (WinRM); when that
    // isn't feasible the admin can supply an explicit account.
    [ObservableProperty] private bool _syncSpecifyCredentials;
    [ObservableProperty] private string _syncUsername = string.Empty;

    /// <summary>Sync-account password, set from the PasswordBox code-behind (PasswordBox can't be bound).</summary>
    public string SyncPassword { get; set; } = string.Empty;

    // Temporary Access Pass (Entra ID): a time-limited passcode for passwordless onboarding. Issued after the
    // user syncs to Entra, so — like cloud groups — selecting it forces a post-create sync. Default 24h, multi-use.
    [ObservableProperty] private bool _issueTap;
    [ObservableProperty] private int _tapLifetimeMinutes = 1440;
    [ObservableProperty] private bool _tapOneTimeUse;
    /// <summary>The issued pass — shown read-only with a Copy button; visible only once (never persisted).</summary>
    [ObservableProperty] private string _tapCode = string.Empty;

    /// <summary>
    /// True when cloud/Exchange groups or a Temporary Access Pass are actually SELECTED — the post-create
    /// sync is then required.
    ///
    /// Ticked rows, not rows present. A template seeds these lists, and unticking every row used to leave
    /// this true: the sync stayed forced on, its checkbox stayed disabled, and CreateAsync then refused to
    /// create anybody until an Entra Connect server was entered for a sync nothing needed. The only way out
    /// was deleting the rows rather than unticking them. Validate() has always counted ticks (see
    /// needsCloud); this is the same question and now gives the same answer.
    /// </summary>
    public bool SyncMandatory =>
        CloudGroups.Any(g => g.Include) || DistributionGroups.Any(g => g.Include) || IssueTap;

    /// <summary>Section-header visibility for the New User group list.</summary>
    public bool HasCloudGroups => CloudGroups.Count > 0;
    public bool HasDistributionGroups => DistributionGroups.Count > 0;

    /// <summary>The sync checkbox is only toggleable when sync isn't mandatory.</summary>
    public bool SyncCheckboxEnabled => !SyncMandatory;

    // Batch-capture mode: the window is being used to configure a row for the bulk-create batch rather than
    // to create a user now. Password + Entra-sync sections are hidden (the batch generates a passphrase per
    // user and runs ONE sync), and the primary button becomes "Add to batch".
    [ObservableProperty] private bool _isBatchCapture;
    public bool IsNormalMode => !IsBatchCapture;
    public bool ShowCreateButton => IsNormalMode && CanCreate;
    public bool ShowRetryButton => IsNormalMode && CanRetrySync;

    /// <summary>The chosen manager's DN (null = none) — exposed so a batch capture can read it back.</summary>
    public string? ManagerDn => _managerDn;

    public bool Created { get; private set; }

    /// <summary>Raised after a user is successfully created (so a non-modal host can refresh).</summary>
    public event Action? UserCreated;

    /// <summary>Raised when a password is generated so the view can push it into the PasswordBox.</summary>
    public event Action<string>? PasswordGenerated;

    public NewUserViewModel(IDirectoryService directory, ITemplateStore store, IDialogService dialogs,
        IGraphService graph, CloudProvisioningService cloudProvisioning, AppSettings settings)
    {
        _directory = directory;
        _store = store;
        _dialogs = dialogs;
        _graph = graph;
        _cloudProvisioning = cloudProvisioning;
        _settings = settings;
        _entraConnectServer = settings.EntraConnectServer ?? string.Empty;
        // The details feed the preview like every other field.
        Details.Changed += RefreshPreview;
        // Selecting cloud / Exchange groups makes the sync mandatory; keep the dependent state in sync.
        CloudGroups.CollectionChanged += OnGroupRowsChanged;
        DistributionGroups.CollectionChanged += OnGroupRowsChanged;
        ReloadTemplates();
    }

    /// <summary>
    /// True when <see cref="RunEntraSync"/> was switched on by the mandatory rule rather than by the
    /// operator, so it can be switched back off when the rule stops applying — and, just as importantly,
    /// left alone when it does not. Someone who ticked the box themselves keeps their choice.
    /// </summary>
    private bool _syncForcedByRule;

    /// <summary>
    /// Re-evaluates everything that depends on which groups are ticked. Called on a collection change AND on
    /// an Include toggle: ticking a checkbox raises PropertyChanged on the ROW, not CollectionChanged on the
    /// list, so subscribing to the list alone left this stale for the whole of the operator's session.
    /// </summary>
    private void RefreshSyncState()
    {
        OnPropertyChanged(nameof(SyncMandatory));
        OnPropertyChanged(nameof(SyncCheckboxEnabled));
        // Section headers stay keyed on rows PRESENT, not rows ticked: a section that vanished when its last
        // box was cleared would take the boxes with it and leave no way to tick one again.
        OnPropertyChanged(nameof(HasCloudGroups));
        OnPropertyChanged(nameof(HasDistributionGroups));

        if (SyncMandatory)
        {
            if (!RunEntraSync) { RunEntraSync = true; _syncForcedByRule = true; }
        }
        else if (_syncForcedByRule)
        {
            RunEntraSync = false;
            _syncForcedByRule = false;
        }
    }

    private void OnGroupRowsChanged(object? _, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        foreach (var row in e.OldItems?.OfType<TemplateCopyGroupRow>() ?? [])
            row.PropertyChanged -= OnGroupRowPropertyChanged;

        foreach (var row in e.NewItems?.OfType<TemplateCopyGroupRow>() ?? [])
            row.PropertyChanged += OnGroupRowPropertyChanged;

        // A Reset (what Clear() raises) names no OldItems, so re-attach from what is actually there now.
        // Detaching first keeps this idempotent.
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            foreach (var row in CloudGroups.Concat(DistributionGroups))
            {
                row.PropertyChanged -= OnGroupRowPropertyChanged;
                row.PropertyChanged += OnGroupRowPropertyChanged;
            }
        }

        RefreshSyncState();
    }

    private void OnGroupRowPropertyChanged(object? _, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TemplateCopyGroupRow.Include)) RefreshSyncState();
    }

    public string? DefaultOu { private get; set; }

    partial void OnIsBatchCaptureChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNormalMode));
        OnPropertyChanged(nameof(ShowCreateButton));
        OnPropertyChanged(nameof(ShowRetryButton));
    }

    partial void OnCanCreateChanged(bool value) => OnPropertyChanged(nameof(ShowCreateButton));
    partial void OnCanRetrySyncChanged(bool value) => OnPropertyChanged(nameof(ShowRetryButton));

    /// <summary>Sets the manager from outside (used when seeding a batch row for editing).</summary>
    public void SetManager(string? dn, string display)
    {
        _managerDn = dn;
        ManagerDisplay = string.IsNullOrWhiteSpace(display) ? "(none)" : display;
        RefreshPreview();
    }

    /// <summary>
    /// Validates the current inputs for adding to a bulk batch (no directory I/O — the batch creates later).
    /// Returns false with a user-facing <paramref name="error"/> when something's missing.
    /// </summary>
    public bool ValidateForCapture(out string error)
    {
        error = string.Empty;
        // No template needed: the checks below are the real requirement, and they hold either way.
        if (string.IsNullOrWhiteSpace(TargetOu)) { error = "A target OU (DN) is required."; return false; }
        var attrs = BuildAttributes();
        if (!attrs.TryGetValue("cn", out var cn) || string.IsNullOrWhiteSpace(cn)) { error = "Could not derive a common name (cn)."; return false; }
        if (!attrs.ContainsKey("sAMAccountName")) { error = "Could not derive a logon name (sAMAccountName)."; return false; }
        if (DescribeSamProblem(attrs["sAMAccountName"]) is { } samError) { error = samError; return false; }
        var needsCloud = CloudGroups.Any(g => g.Include) || DistributionGroups.Any(g => g.Include) || IssueTap;
        if (needsCloud && string.IsNullOrWhiteSpace(Upn)) { error = "A routable UPN is required for cloud / Exchange groups or a Temporary Access Pass."; return false; }
        if (IssueTap && (TapLifetimeMinutes < 10 || TapLifetimeMinutes > 43200)) { error = "Temporary Access Pass lifetime must be 10–43200 minutes."; return false; }
        return true;
    }

    // Set while ReloadTemplates() rebuilds the list so the transient SelectedChoice churn (Clear()
    // → null, then a fresh choice wrapping the same template) does NOT re-seed the form and wipe the
    // operator's in-progress edits. A genuine change of selection still re-seeds.
    private bool _suppressReseed;

    public void ReloadTemplates()
    {
        // Captured BEFORE the rebuild, because clearing the list makes the combo report no selection.
        // The whole choice, not its name: a name cannot say whether from-scratch was the choice.
        var previous = SelectedChoice;
        var previousName = previous?.Template?.Name;
        _suppressReseed = true;
        try
        {
            Templates.Clear();
            Templates.Add(new TemplateChoice(null)); // “no template — start from scratch”
            foreach (var t in _store.LoadAll()) Templates.Add(new TemplateChoice(t));
            SelectedChoice = TemplateChoice.Resolve(Templates, previous, _settings.DefaultTemplateName);
        }
        finally { _suppressReseed = false; }

        // Re-seed on the first load, and afterwards only when the effective selection really changed
        // (the selected template was deleted since). NOT on a background reload that kept the same
        // choice, which would discard edited groups / OU / name fields every time the window
        // reactivates — the reload that follows choosing “start from scratch” included.
        if (previous is null || !string.Equals(SelectedTemplate?.Name, previousName, StringComparison.OrdinalIgnoreCase))
            ReseedFromTemplate(SelectedTemplate);
    }

    partial void OnSelectedChoiceChanged(TemplateChoice? value)
    {
        // These track the selection whatever caused it, the transient churn of a rebuild included: a
        // stale IsFromScratch would leave the Details block showing while a template is selected.
        OnPropertyChanged(nameof(SelectedTemplate));
        OnPropertyChanged(nameof(IsFromScratch));
        if (_suppressReseed) return; // background reload — keep the in-progress form intact
        ReseedFromTemplate(value?.Template);
    }

    /// <summary>Resets the editable form (groups, OU, manager, suggestions) to the template's defaults.</summary>
    /// <remarks>
    /// Switching to “no template” clears what the TEMPLATE supplied — its groups, and the manager it
    /// defaulted — and leaves everything typed alone. Names, logon name, email and the target OU survive,
    /// because losing a half-filled form to a dropdown is not something to make anyone risk.
    /// </remarks>
    private void ReseedFromTemplate(UserTemplate? value)
    {
        OnPremGroups.Clear();
        CloudGroups.Clear();
        DistributionGroups.Clear();
        OnPropertyChanged(nameof(IsFromScratch));
        if (value is null)
        {
            // The manager came from the template, so it goes with it. Everything else stays.
            _managerDn = null;
            ManagerDisplay = "(none)";
        }
        if (value is not null)
        {
            TargetOu = string.IsNullOrWhiteSpace(value.TargetOu) ? (DefaultOu ?? string.Empty) : value.TargetOu;
            UpnSuffix = value.UpnSuffix;
            Enabled = value.EnabledByDefault;
            MustChangePassword = value.MustChangePasswordAtNextLogon;
            _managerDn = value.AttributeDefaults.TryGetValue("manager", out var mgr) && !string.IsNullOrWhiteSpace(mgr) ? mgr : null;
            ManagerDisplay = _managerDn is null ? "(none)" : NameResolver.RdnFallback(_managerDn);

            // Seed the editable group lists from the template (the operator can add/remove before creating).
            foreach (var dn in value.GroupDns)
                OnPremGroups.Add(new TemplateCopyGroupRow { Name = NameResolver.RdnFallback(dn), Id = dn, Channel = GroupChannel.OnPremAd });
            foreach (var g in value.CloudGroups)
                CloudGroups.Add(new TemplateCopyGroupRow { Name = g.Name, Id = g.Id, Channel = GroupChannel.EntraGraph });
            foreach (var g in value.DistributionGroups)
                DistributionGroups.Add(new TemplateCopyGroupRow { Name = g.Name, Id = g.Id, Channel = GroupChannel.ExchangeOnline, Smtp = g.Smtp });
        }
        // The template's details go into the fields, except over anything the operator has typed. With no
        // template, the fields the template filled are cleared, like its groups and manager.
        Details.ApplyDefaults(value?.AttributeDefaults);
        // (CloudGroups.CollectionChanged keeps SyncMandatory/RunEntraSync in sync.)
        ApplySuggestions(force: true); // a new template resets the suggested email/UPN/proxies
        RefreshPreview();
    }

    // A TAP needs the user in Entra first, so it forces the post-create sync — through the same rule as the
    // groups, which means clearing it releases the sync again instead of stranding it on.
    partial void OnIssueTapChanged(bool value) => RefreshSyncState();

    partial void OnFirstNameChanged(string value) { ApplySuggestions(force: false); RefreshPreview(); }
    partial void OnLastNameChanged(string value) { ApplySuggestions(force: false); RefreshPreview(); }
    partial void OnMiddleNameChanged(string value) { ApplySuggestions(force: false); RefreshPreview(); }
    partial void OnInitialsChanged(string value) { ApplySuggestions(force: false); RefreshPreview(); }

    // Nothing is derived from the employee ID, so unlike the name fields this only refreshes the preview.
    partial void OnEmployeeIdChanged(string value) => RefreshPreview();
    partial void OnSamOverrideChanged(string value) { ApplySuggestions(force: false); RefreshPreview(); }
    partial void OnUpnSuffixChanged(string value) { ApplySuggestions(force: false); RefreshPreview(); }
    // Without these the secrets panel never appears: HasSecrets is computed, so it has to be told.
    partial void OnGeneratedPasswordChanged(string value) => OnPropertyChanged(nameof(HasSecrets));
    partial void OnTapCodeChanged(string value) => OnPropertyChanged(nameof(HasSecrets));

    partial void OnEmailChanged(string value) => RefreshPreview();
    partial void OnUpnChanged(string value) => RefreshPreview();
    partial void OnProxyAddressesTextChanged(string value) => RefreshPreview();

    /// <summary>Snapshots the current entry fields into the shared builder's input.</summary>
    private UserAttributeBuilder.Input BuilderInput() => new()
    {
        Template = SelectedTemplate,
        ExtraAttributes = ExtraAttributes(),
        FormOwnedAttributes = UserDetailsViewModel.OwnedLdap,
        FirstName = FirstName, MiddleName = MiddleName, LastName = LastName, Initials = Initials,
        SamOverride = SamOverride, UpnSuffix = UpnSuffix,
        Email = Email, Upn = Upn, ManagerDn = _managerDn, ProxyAddressesText = ProxyAddressesText,
        EmployeeId = EmployeeId,
    };

    /// <summary>
    /// Recomputes suggested email / UPN / proxy values from the template and the entered name (via the
    /// shared <see cref="UserAttributeBuilder"/>). When not forcing, only fields the user hasn't manually
    /// changed are updated.
    /// </summary>
    private void ApplySuggestions(bool force)
    {
        // Runs with no template too: the UPN still follows from the logon name and suffix, and mail and
        // proxies simply have nothing to suggest.
        var s = UserAttributeBuilder.Suggest(BuilderInput());
        if (force || Email == _lastEmailSuggestion) { Email = s.Email; _lastEmailSuggestion = s.Email; }
        if (force || Upn == _lastUpnSuggestion) { Upn = s.Upn; _lastUpnSuggestion = s.Upn; }
        if (force || ProxyAddressesText == _lastProxySuggestion) { ProxyAddressesText = s.ProxyText; _lastProxySuggestion = s.ProxyText; }
        var display = UserAttributeBuilder.SuggestDisplayName(BuilderInput());
        if (force || DisplayName == _lastDisplaySuggestion) { DisplayName = display; _lastDisplaySuggestion = display; }
    }

    private IReadOnlyList<string> ResolvedProxies() => UserAttributeBuilder.ResolveProxies(ProxyAddressesText);

    [RelayCommand]
    private void GeneratePassword()
    {
        var pwd = PassphraseGenerator.Generate();
        Password = pwd;
        GeneratedPassword = pwd;          // shown read-only so the admin can copy/relay it
        PasswordGenerated?.Invoke(pwd);   // mirror into the (unbindable) PasswordBox
    }

    [RelayCommand]
    private void ManageTemplates()
    {
        _dialogs.ShowTemplateEditor();
        ReloadTemplates();
    }

    [RelayCommand]
    private void BrowseOu()
    {
        var dn = _dialogs.PickContainer(TargetOu);
        if (dn is not null) TargetOu = dn;
    }

    [RelayCommand]
    private void PickManager()
    {
        var picked = _dialogs.PickObjects("Select manager", AdObjectType.User, multiSelect: false);
        if (picked is null || picked.Count == 0) return;
        _managerDn = picked[0].DistinguishedName;
        ManagerDisplay = picked[0].Name;
        RefreshPreview();
    }

    [RelayCommand]
    private void ClearManager()
    {
        _managerDn = null;
        ManagerDisplay = "(none)";
        RefreshPreview();
    }

    [RelayCommand]
    private void AddGroups()
    {
        // One picker spans on-prem AD, Entra ID (Graph), and Exchange Online distribution groups; route each
        // pick into the collection that matches its apply channel.
        var picked = _dialogs.PickGroupsHybrid("Add the new user to groups (on-prem + cloud + Exchange)");
        if (picked is null) return;
        foreach (var g in picked)
        {
            switch (g.Channel)
            {
                case GroupChannel.OnPremAd when g.Dn is not null:
                    if (OnPremGroups.All(x => !string.Equals(x.Id, g.Dn, StringComparison.OrdinalIgnoreCase)))
                        OnPremGroups.Add(new TemplateCopyGroupRow { Name = g.Name, Id = g.Dn, Channel = GroupChannel.OnPremAd });
                    break;
                case GroupChannel.EntraGraph when g.CloudId is not null:
                    if (CloudGroups.All(x => !string.Equals(x.Id, g.CloudId, StringComparison.OrdinalIgnoreCase)))
                        CloudGroups.Add(new TemplateCopyGroupRow { Name = g.Name, Id = g.CloudId, Channel = GroupChannel.EntraGraph });
                    break;
                case GroupChannel.ExchangeOnline:
                    if (DistributionGroups.All(x => !string.Equals(x.Id, g.CloudId ?? g.Smtp, StringComparison.OrdinalIgnoreCase)))
                        DistributionGroups.Add(new TemplateCopyGroupRow { Name = g.Name, Id = g.CloudId ?? string.Empty, Channel = GroupChannel.ExchangeOnline, Smtp = g.Smtp });
                    break;
            }
        }
    }

    [RelayCommand]
    private void RemoveGroup(TemplateCopyGroupRow? row) { if (row is not null) OnPremGroups.Remove(row); }

    [RelayCommand]
    private void RemoveCloudGroup(TemplateCopyGroupRow? row) { if (row is not null) CloudGroups.Remove(row); }

    [RelayCommand]
    private void RemoveDistributionGroup(TemplateCopyGroupRow? row) { if (row is not null) DistributionGroups.Remove(row); }

    [RelayCommand]
    private async Task CreateAsync()
    {
        // No template needed: the cn and logon-name checks below are the real requirement, and they
        // hold whether the values came from a template or were typed.
        if (string.IsNullOrWhiteSpace(TargetOu)) { Status = "A target OU (DN) is required."; return; }

        var attributes = BuildAttributes();
        if (!attributes.TryGetValue("cn", out var cn) || string.IsNullOrWhiteSpace(cn)) { Status = "Could not derive a common name (cn)."; return; }
        if (!attributes.ContainsKey("sAMAccountName")) { Status = "Could not derive a logon name (sAMAccountName)."; return; }
        if (DescribeSamProblem(attributes["sAMAccountName"]) is { } samError) { Status = samError; return; }

        var cloudGroups = CloudGroups.Where(g => g.Include).Select(g => new CloudGroupRef { Id = g.Id, Name = g.Name }).ToList();
        var distributionGroups = DistributionGroups.Where(g => g.Include).Select(g => new DistributionGroupRef { Id = g.Id, Name = g.Name, Smtp = g.Smtp ?? string.Empty }).ToList();
        var selectedOnPremDns = OnPremGroups.Where(g => g.Include).Select(g => g.Id).ToList();
        var doSync = RunEntraSync || cloudGroups.Count > 0 || distributionGroups.Count > 0 || IssueTap;

        // Fail fast on cloud prerequisites BEFORE creating anything on-prem.
        if (cloudGroups.Count > 0 || distributionGroups.Count > 0 || IssueTap)
        {
            if (!_graph.IsSignedIn) { Status = "Sign in to Entra ID (File ▸ Settings ▸ Cloud) before creating a user with cloud / Exchange groups or a Temporary Access Pass."; return; }
            if (string.IsNullOrWhiteSpace(Upn)) { Status = "A routable UPN is required to match the user in Entra ID for cloud / Exchange groups or a Temporary Access Pass."; return; }
        }
        if (IssueTap && (TapLifetimeMinutes < 10 || TapLifetimeMinutes > 43200))
        {
            Status = "Temporary Access Pass lifetime must be between 10 and 43200 minutes (30 days).";
            return;
        }
        if (doSync && string.IsNullOrWhiteSpace(EntraConnectServer))
        {
            Status = "Enter the Entra Connect server to run the post-create sync.";
            return;
        }
        if (doSync && SyncSpecifyCredentials && string.IsNullOrWhiteSpace(SyncUsername))
        {
            Status = "Enter the sync-account username, or clear “Use a specific account” to run as the current Windows user.";
            return;
        }

        // Reject a duplicate logon name up front (AD would also reject it, but with a cryptic error).
        var sam = attributes["sAMAccountName"];
        Status = "Checking logon name…";
        try
        {
            if ((await _directory.FindExistingSamAccountNamesAsync(new[] { sam })).Contains(sam))
            {
                Status = $"The logon name “{sam}” already exists — choose a different one.";
                _dialogs.Alert("Logon name already exists",
                    $"A user or object with the logon name (sAMAccountName) “{sam}” already exists in the directory.\n\n" +
                    "Change the logon name and try again.");
                return;
            }
        }
        catch (Exception ex)
        {
            // Couldn't verify (transient/search error) — let AD enforce uniqueness on create rather than blocking.
            AppLog.Instance.Warn($"Could not pre-check logon-name uniqueness for '{sam}': {DirectoryService.Friendly(ex)}");
        }

        // Validate the chosen groups still exist; missing ones are reported and skipped (not a hard failure).
        Status = "Checking groups…";
        var (onPremGroups, missingOnPrem) = await PartitionExistingOnPremGroupsAsync(selectedOnPremDns);
        var (validCloudGroups, missingCloud) = cloudGroups.Count > 0
            ? await PartitionExistingCloudGroupsAsync(cloudGroups)
            : (new List<CloudGroupRef>(), new List<string>());

        var lines = new List<string> { $"Create user in: {TargetOu}" };
        lines.AddRange(Preview.Select(p => $"{p.Friendly}: {p.Value}"));
        if (onPremGroups.Count > 0) lines.Add($"Add to {onPremGroups.Count} on-prem group(s)");
        if (validCloudGroups.Count > 0) lines.Add($"Add to {validCloudGroups.Count} cloud group(s) after an Entra Connect sync");
        if (distributionGroups.Count > 0) lines.Add($"Add to {distributionGroups.Count} Exchange distribution group(s) after an Entra Connect sync");
        if (validCloudGroups.Count == 0 && distributionGroups.Count == 0 && doSync)
            lines.Add($"Run an Entra Connect delta sync on {EntraConnectServer} after creating");
        if (IssueTap) lines.Add($"Issue a Temporary Access Pass (valid {TapLifetimeMinutes} min, {(TapOneTimeUse ? "one-time use" : "multi-use")}) once the user syncs");
        if (missingOnPrem.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("⚠ These on-prem groups in the template no longer exist and will be SKIPPED:");
            lines.AddRange(missingOnPrem.Select(m => "   • " + m));
        }
        if (missingCloud.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("⚠ These cloud groups in the template no longer exist and will be SKIPPED:");
            lines.AddRange(missingCloud.Select(m => "   • " + m));
        }

        if (!_dialogs.Confirm("Create user", $"Create “{cn}”?", lines))
            return;

        IsBusy = true;
        ProgressSteps.Clear();
        ShowProgress = true; // always show the outcome log; the window no longer auto-closes
        Status = "Creating…";
        try
        {
            if (missingOnPrem.Count > 0) Step($"⚠ Skipping {missingOnPrem.Count} missing on-prem group(s): {string.Join(", ", missingOnPrem)}");
            if (missingCloud.Count > 0) Step($"⚠ Skipping {missingCloud.Count} missing cloud group(s): {string.Join(", ", missingCloud)}");

            var passwordRequested = !string.IsNullOrEmpty(Password);
            var result = await _directory.CreateUserAsync(
                TargetOu, attributes, onPremGroups,
                passwordRequested ? Password : null, Enabled, MustChangePassword,
                ResolvedProxies());
            Created = true;
            CanCreate = false; // on-prem account now exists — never offer Create again for this window
            UserCreated?.Invoke();
            _createdDn = result.DistinguishedName;
            Step($"✓ Created {result.DistinguishedName}");

            // What the account was actually created with. Recorded AFTER the create succeeded, because
            // until then these are a proposal; the object now exists with exactly these on it. Proxy
            // addresses are sent separately from the attribute dictionary, so they are folded in here to
            // match what the operator reviewed in the preview before pressing Create.
            foreach (var line in OperationLog.DescribeAttributes(
                         attributes.Concat(ResolvedProxies().Select(
                             p => new KeyValuePair<string, string>("proxyAddresses", p)))))
                Step(line);

            if (passwordRequested)
            {
                if (result.PasswordSet)
                {
                    Step("✓ Password set.");
                }
                else
                {
                    // Both ADSI SetPassword and the unicodePwd fallback failed — the channel isn't encrypted.
                    Step("⚠ Password was NOT set — account left disabled. The connection isn't encrypted (no LDAPS and the bind didn't negotiate Kerberos sign+seal).");
                    _dialogs.Alert("Password not set",
                        $"{result.DistinguishedName} was created, but the password could NOT be set, so the account is DISABLED.\n\n" +
                        "The connection isn't encrypted (no LDAPS, and the bind didn't negotiate Kerberos sign+seal). " +
                        "Reconnect securely, then reset the password and enable the account.");
                }
            }

            if (!doSync)
            {
                Status = $"Created {result.DistinguishedName}.";
                return; // outcome stays visible in the progress panel; the user closes the window
            }

            await RunPostCreateCloudAsync(validCloudGroups, distributionGroups);
        }
        catch (Exception ex)
        {
            Status = DirectoryService.Friendly(ex);
            Step("✗ " + Status);
            // The on-prem account was created but the cloud sync step threw — let the operator re-attempt the sync.
            if (Created && doSync)
            {
                _pendingCloudGroups = validCloudGroups;
                _pendingDistributionGroups = distributionGroups;
                CanRetrySync = true;
                _dialogs.Alert("Entra Connect sync failed",
                    $"The on-prem user account was created, but the Entra Connect sync step failed:\n\n{Status}\n\n" +
                    "You can retry the sync, or close this window and run a sync later.");
            }
            else if (!ShowProgress) _dialogs.Alert("Create failed", Status);
        }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// Cancels the cloud phase — the waiting for Entra to catch up, and the group adds that follow.
    /// </summary>
    /// <remarks>
    /// The on-prem account is already created by the time any of this runs, so cancelling never undoes
    /// anything; it stops waiting. Without it a retry tuned for a slow tenant has no exit but killing the
    /// app — the very failure the Entra Connect sync timeout was added to prevent.
    /// </remarks>
    private CancellationTokenSource? _cloudCts;

    /// <summary>True while the cloud phase is running and can still be stopped.</summary>
    [ObservableProperty] private bool _canCancelCloud;

    [RelayCommand(CanExecute = nameof(CanCancelCloud))]
    private void CancelCloud()
    {
        Step("• Cancelling… the account is already created; this stops the cloud steps only.");
        _cloudCts?.Cancel();
    }

    /// <summary>
    /// Owns the cancellation for the cloud phase, so the phase itself keeps its shape and its early
    /// returns. A cancel reports what DID happen: the account exists, and whichever groups were added
    /// before the stop are still added — a flat “cancelled” would send someone looking for a user that is
    /// already there.
    /// </summary>
    private async Task RunPostCreateCloudAsync(IReadOnlyList<CloudGroupRef> cloudGroups, IReadOnlyList<DistributionGroupRef> distributionGroups)
    {
        _cloudCts?.Dispose();
        _cloudCts = new CancellationTokenSource();
        CanCancelCloud = true;
        CancelCloudCommand.NotifyCanExecuteChanged();
        try
        {
            await RunPostCreateCloudCoreAsync(cloudGroups, distributionGroups, _cloudCts.Token);
        }
        catch (OperationCanceledException)
        {
            Status = "Cancelled. The user was created; some cloud steps may not have run.";
            Step("✗ Cancelled. The account exists. Add cloud / Exchange groups or issue a TAP from its Cloud tab.");
            _pendingCloudGroups = cloudGroups;
            _pendingDistributionGroups = distributionGroups;
            CanRetrySync = true;
        }
        finally
        {
            CanCancelCloud = false;
            CancelCloudCommand.NotifyCanExecuteChanged();
        }
    }
    /// <summary>Runs the Entra Connect delta sync, waits for the new user to appear in Entra, then adds cloud
    /// (Graph) groups and Exchange Online distribution groups.</summary>
    private async Task RunPostCreateCloudCoreAsync(
        IReadOnlyList<CloudGroupRef> cloudGroups, IReadOnlyList<DistributionGroupRef> distributionGroups,
        CancellationToken ct)
    {
        // A fresh attempt: clear any prior retry offer; it's re-enabled below if this attempt doesn't complete.
        CanRetrySync = false;

        // 1. Kick off a delta sync on the Entra Connect server (current Windows identity, or a supplied account, over WinRM).
        var sync = await _cloudProvisioning.RunDeltaSyncAsync(
            EntraConnectServer, SyncSpecifyCredentials ? SyncUsername : null,
            SyncSpecifyCredentials ? SyncPassword : null, _settings, Step);
        if (!sync.Success)
        {
            // The on-prem account is already created — surface the sync failure but keep the window open so the
            // operator can re-attempt the sync (button) or close.
            var error = sync.Output.Replace(Environment.NewLine, " ").Trim();
            Step("✗ Entra Connect sync failed: " + error);
            Status = "The on-prem account was created, but the Entra Connect sync failed. Retry the sync or close.";
            _pendingCloudGroups = cloudGroups;
            _pendingDistributionGroups = distributionGroups;
            CanRetrySync = true;
            _dialogs.Alert("Entra Connect sync failed",
                $"The on-prem user account was created successfully, but the Entra Connect delta sync failed:\n\n{sync.Output}\n\n" +
                "You can retry the sync, or close this window and run a sync later.");
            return;
        }
        Step("✓ Delta sync started.");

        // Cloud/Exchange groups and/or a Temporary Access Pass all need the synced user; otherwise the sync was the whole job.
        bool needCloudUser = cloudGroups.Count > 0 || distributionGroups.Count > 0 || IssueTap;
        if (!needCloudUser) { Status = "User created and a delta sync was started."; Step("Done."); return; }

        // 2. Wait for the synced user to show up in Entra (initial settle, then poll).
        Step("• Waiting for the user to appear in Entra ID (this can take a minute)…");
        var cloudUser = await _cloudProvisioning.PollForCloudUserAsync(Upn.Trim(), Step);
        if (cloudUser is null)
        {
            Status = "User created, but it hadn't synced to Entra ID in time — cloud groups / Temporary Access Pass were NOT applied.";
            Step("✗ Not found in Entra ID within the wait window. Retry the sync, or run one later and add cloud / Exchange groups / issue a TAP from the user's Cloud tab.");
            _pendingCloudGroups = cloudGroups;
            _pendingDistributionGroups = distributionGroups;
            CanRetrySync = true; // let the operator re-run the sync without recreating the user
            return;
        }
        Step("✓ Found in Entra ID.");

        // 3a. Add the user to each Entra (Graph) cloud group.
        int ok = 0, failed = 0;
        if (cloudGroups.Count > 0)
        {
            Step("• Adding cloud groups…");
            (ok, failed) = await _cloudProvisioning.AddUserToGroupsAsync(cloudUser.Id, cloudGroups, Step, ct);
        }

        // 3b. Add the user to each Exchange Online distribution group (Graph can't; member identity = the UPN).
        int dok = 0, dfailed = 0;
        if (distributionGroups.Count > 0)
        {
            Step("• Adding Exchange distribution groups…");
            (dok, dfailed) = await _cloudProvisioning.AddUserToDistributionGroupsAsync(Upn.Trim(), distributionGroups, Step, ct);
        }

        // 4. Issue a Temporary Access Pass, if requested. The pass is captured into TapCode (shown once + copyable).
        if (IssueTap)
        {
            Step("• Issuing a Temporary Access Pass…");
            var tap = await _cloudProvisioning.IssueTemporaryAccessPassAsync(cloudUser.Id, TapLifetimeMinutes, TapOneTimeUse, Step, ct);
            if (tap is { Pass.Length: > 0 }) TapCode = tap.Pass;
        }

        var summary = "User created";
        if (cloudGroups.Count > 0) summary += $"; added to {ok} cloud group(s)" + (failed > 0 ? $", {failed} failed" : "");
        if (distributionGroups.Count > 0) summary += $"; added to {dok} distribution group(s)" + (dfailed > 0 ? $", {dfailed} failed" : "");
        if (TapCode.Length > 0) summary += "; Temporary Access Pass issued (copy it now)";
        Status = summary + ".";
        Step("Done.");
    }

    /// <summary>
    /// Re-attempts the post-create Entra Connect sync (and any pending cloud-group adds) after a failure.
    /// The on-prem account already exists, so this never recreates the user.
    /// </summary>
    [RelayCommand]
    private async Task RetrySyncAsync()
    {
        if (!Created) return;
        IsBusy = true;
        Step("• Retrying Entra Connect sync…");
        try
        {
            await RunPostCreateCloudAsync(_pendingCloudGroups, _pendingDistributionGroups);
        }
        catch (Exception ex)
        {
            Status = DirectoryService.Friendly(ex);
            Step("✗ " + Status);
            CanRetrySync = true; // leave the door open for another attempt
        }
        finally { IsBusy = false; }
    }


    /// <summary>
    /// The progress lines as one block of text, with a header naming what was done, to whom, by whom and
    /// when. Backs both **Copy log** and **Save log…**.
    ///
    /// The steps deliberately carry no secret: the password step says only that it was set, and the
    /// Temporary Access Pass reporter says only that one was issued. Neither value is ever written here.
    /// There is a test that keeps it that way.
    /// </summary>
    /// <summary>
    /// The distinguished name of the account this window created, once it has one. Null before that, and
    /// after a failure — which is exactly when the record has to fall back to what the operator typed.
    /// </summary>
    private string? _createdDn;

    /// <summary>Who the record is about: the real DN once it exists, else the best name available.</summary>
    private string LogSubject => string.IsNullOrWhiteSpace(_createdDn) ? LogFileSubject : _createdDn!;

    /// <summary>
    /// The short name a log FILE is named after. Deliberately not the DN: a distinguished name is full of
    /// commas and equals signs, and sanitising one produces an unreadable file name.
    /// </summary>
    private string LogFileSubject
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(SamOverride)) return SamOverride.Trim();
            var typed = $"{FirstName} {LastName}".Trim();
            return string.IsNullOrWhiteSpace(typed) ? "user" : typed;
        }
    }

    public string LogText => OperationLog.BuildCreationRecord(
        "New user", LogSubject, _directory.Current?.Username, DateTime.Now, ProgressSteps, Status);

    /// <summary>There is nothing to copy or save until something has actually been attempted.</summary>
    public bool HasLog => ProgressSteps.Count > 0;

    /// <summary>
    /// Writes the record to a file the operator chooses, defaulting to the operation-log folder — the same
    /// one scenario logs and deleted-group records go to, so a ticket's paperwork ends up together.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasLog))]
    private void SaveLog()
    {
        if (!HasLog) return; // belt and braces: the command is gated on the same thing

        var suggested = OperationLog.SuggestFileName("new-user", LogFileSubject, DateTime.Now);
        var folder = OperationLog.ResolveDirectory(_settings);

        var path = _dialogs.PromptSaveFile(
            "Log files (*.log)|*.log|Text files (*.txt)|*.txt|All files (*.*)|*.*", suggested, folder);
        // Empty counts as cancelled too: File.WriteAllText throws on an empty path, which would read
        // to the operator as the SAVE having failed when they had simply closed the dialog.
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(path, LogText);
            Status = $"Log saved to {path}.";
            AppLog.Instance.Info($"New user record saved to {path}.");
        }
        catch (Exception ex)
        {
            // The account was still created; a failed log write must not read as a failed creation.
            Status = "The user was created, but the log could not be saved: " + ex.Message;
            AppLog.Instance.Warn("Could not save the creation record: " + ex.Message);
        }
    }

    private void Step(string text)
    {
        ProgressSteps.Add(text);
        OnPropertyChanged(nameof(HasLog));
        SaveLogCommand.NotifyCanExecuteChanged();
        Status = text;
    }

    /// <summary>Splits the template's on-prem group DNs into those that still exist and the (display names of) missing ones.</summary>
    private async Task<(List<string> Existing, List<string> MissingNames)> PartitionExistingOnPremGroupsAsync(IReadOnlyList<string> dns)
    {
        var existing = new List<string>();
        var missing = new List<string>();
        foreach (var dn in dns)
        {
            bool ok;
            try { ok = await _directory.ExistsAsync(dn); }
            catch { ok = true; } // a transient lookup failure shouldn't silently drop the group — let the add try
            if (ok) existing.Add(dn);
            else missing.Add(NameResolver.RdnFallback(dn));
        }
        return (existing, missing);
    }

    /// <summary>Splits the template's cloud groups into those that still exist and the names of the missing ones.</summary>
    private async Task<(List<CloudGroupRef> Existing, List<string> MissingNames)> PartitionExistingCloudGroupsAsync(IReadOnlyList<CloudGroupRef> groups)
    {
        var existing = new List<CloudGroupRef>();
        var missing = new List<string>();
        foreach (var g in groups)
        {
            bool ok;
            try { ok = await _graph.GroupExistsAsync(g.Id); }
            catch { ok = true; } // don't pre-skip on a transient/permission error; the add step will report it
            if (ok) existing.Add(g);
            else missing.Add(string.IsNullOrWhiteSpace(g.Name) ? g.Id : g.Name);
        }
        return (existing, missing);
    }

    private void RefreshPreview()
    {
        Preview.Clear();
        var attributes = BuildAttributes();
        foreach (var (ldap, value) in attributes)
            Preview.Add(new PreviewRow(AttributeCatalog.Friendly(ldap), ldap, value));
        SamProblem = DescribeSamProblem(attributes.TryGetValue("sAMAccountName", out var sam) ? sam : null) ?? string.Empty;
        foreach (var proxy in ResolvedProxies())
            Preview.Add(new PreviewRow("Proxy address", "proxyAddresses", proxy));
    }

    /// <summary>Resolves the template defaults + computed cn/sam/upn into a concrete attribute set
    /// (delegated to the shared <see cref="UserAttributeBuilder"/>).</summary>
    private IReadOnlyDictionary<string, string> BuildAttributes() =>
        // No short circuit for a missing template. The builder derives cn, sAMAccountName, displayName
        // and the UPN from the typed names and applies the Details fields on top; returning an empty
        // set here is what made from-scratch fail at “could not derive a common name”.
        UserAttributeBuilder.Build(BuilderInput()).Attributes;
}
