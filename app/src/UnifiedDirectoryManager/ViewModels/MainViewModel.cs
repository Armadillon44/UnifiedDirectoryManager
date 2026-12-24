using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnifiedDirectoryManager.Models;
using UnifiedDirectoryManager.Services;

namespace UnifiedDirectoryManager.ViewModels;

public enum EditPaneDock { Right, Bottom }

/// <summary>Root view model for the main window: tree, object list, and the editable detail pane.</summary>
public partial class MainViewModel : ObservableObject
{
    private readonly IDirectoryService _directory;
    private readonly IDialogService _dialogs;
    private readonly IScenarioStore _scenarios;
    private readonly ISettingsStore _settingsStore;
    private readonly IGraphService _graph;
    private readonly IExchangeService _exchange;
    private readonly ICredentialStore _credentials;
    private readonly ISavedSearchStore _savedSearches;
    private readonly ReferenceMaintenance? _groupLinks;
    private TreeNodeViewModel? _cloudRoot;
    private TreeNodeViewModel? _exchangeRoot;
    private bool _scenarioRunning; // guards against a second (fire-and-forget) scenario run overlapping
    private bool _suppressNodeLoad; // set while the tree selection is moved programmatically before an explicit load

    public AppSettings Settings { get; }

    public ObservableCollection<TreeNodeViewModel> RootNodes { get; } = new();

    private TreeNodeViewModel? _favoritesRoot;

    /// <summary>The domain favourites are filed under. Null before a connection, when a DN means nothing.</summary>
    private string? FavoritesDomain => _directory.IsConnected ? _directory.Current?.DomainFqdn : null;

    /// <summary>
    /// Rebuilds the Favourites row from settings and puts it at the TOP of the tree, which is the whole
    /// point of the feature: reaching a much-used OU should not mean drilling through the structure again.
    ///
    /// Rebuilt wholesale rather than patched, so the row can never drift from what is stored.
    /// </summary>
    private void RebuildFavorites()
    {
        var pins = Favorites.For(Settings, FavoritesDomain);
        if (pins.Count == 0)
        {
            // Nothing pinned: no empty expander to open and find nothing in.
            if (_favoritesRoot is not null) { RootNodes.Remove(_favoritesRoot); _favoritesRoot = null; }
            return;
        }

        if (_favoritesRoot is null)
        {
            _favoritesRoot = new TreeNodeViewModel(null, "Favourites", _directory, SetError);
            RootNodes.Insert(0, _favoritesRoot);
            _favoritesRoot.IsExpanded = true;
        }

        _favoritesRoot.Children.Clear();
        foreach (var pin in pins)
        {
            // The name comes from the entry every time it is shown, never from a copy taken when it was
            // pinned, so a favourite cannot show a name the thing it points at no longer has.
            var name = pin.Kind == FavoriteKind.Container
                ? NameResolver.RdnFallback(pin.Value)
                : pin.Value;
            _favoritesRoot.Children.Add(new TreeNodeViewModel(pin, name, _directory, SetError));
        }
    }

    /// <summary>
    /// Opens a favourite, having first confirmed the thing it points at is still there. The list swallows
    /// its own errors, so without the check a pin to a deleted OU would show an empty list — which reads as
    /// "that OU is empty now", not as "that OU is gone".
    /// </summary>
    private async Task OpenFavoriteAsync(TreeNodeViewModel node)
    {
        if (node.Favorite is { Kind: FavoriteKind.SavedSearch }) { RunFavoriteSearch(node); return; }
        if (node.Favorite is not { Kind: FavoriteKind.Container }) return;
        try
        {
            await _directory.GetBasicInfoAsync(node.DistinguishedName);
            node.IsUnavailable = false;
        }
        catch (Exception ex)
        {
            // Left in place, not removed. A domain controller being briefly unreachable is not evidence that
            // an OU was deleted, and quietly dropping someone's pin is the worse of the two mistakes.
            node.IsUnavailable = true;
            SetError($"“{node.Name}” could not be opened: {DirectoryService.Friendly(ex)}. "
                     + "It may have been renamed, moved or deleted — unpin it from its right-click menu.");
            return;
        }
        await List.LoadContainerAsync(node.DistinguishedName);
    }

    /// <summary>
    /// Runs a pinned saved search. The query is read from the store at the moment it is clicked, never
    /// copied into the pin, so editing a saved search changes what its favourite does — which is what an
    /// operator who edited it expects.
    /// </summary>
    private void RunFavoriteSearch(TreeNodeViewModel node)
    {
        var name = node.Favorite!.Value;
        var search = _savedSearches.LoadAll()
            .FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        if (search?.Query is null)
        {
            // Same reasoning as a missing OU: mark it, leave it, and say what to do about it. The list
            // swallows its own errors, so without this a deleted search would just show an empty list.
            node.IsUnavailable = true;
            SetError($"The saved search “{name}” could not be found — it may have been renamed or deleted. "
                     + "Unpin it from its right-click menu.");
            return;
        }
        node.IsUnavailable = false;
        StatusMessage = $"Showing “{name}”.";
        _ = List.LoadQueryAsync(search.Query);
    }

    /// <summary>
    /// Hands the Advanced Search dialog just enough to pin a saved search, without handing it the settings.
    /// Nothing is offered before a connection: favourites are filed per domain, so there would be nowhere
    /// to file it.
    /// </summary>
    private SavedSearchPinning? SearchPinning() =>
        FavoritesDomain is null ? null : new SavedSearchPinning(
            name => Favorites.Contains(Settings, FavoritesDomain,
                        new FavoriteEntry { Kind = FavoriteKind.SavedSearch, Value = name }),
            name =>
            {
                var entry = new FavoriteEntry { Kind = FavoriteKind.SavedSearch, Value = name };
                var pinned = Favorites.Contains(Settings, FavoritesDomain, entry);
                if (pinned) Favorites.Remove(Settings, FavoritesDomain, entry);
                else Favorites.Add(Settings, FavoritesDomain, entry);
                _settingsStore.Save(Settings);
                RebuildFavorites();
                StatusMessage = pinned ? $"Unpinned “{name}”." : $"Pinned “{name}”.";
            });

    /// <summary>Pins a container. Saves immediately: a pin lost to a crash is a pin the operator has to notice.</summary>
    public void PinNode(TreeNodeViewModel? node)
    {
        if (node is null || !node.CanPin) return;
        var entry = new FavoriteEntry { Kind = FavoriteKind.Container, Value = node.DistinguishedName };
        if (!Favorites.Add(Settings, FavoritesDomain, entry))
        {
            StatusMessage = $"“{node.Name}” is already pinned.";
            return;
        }
        _settingsStore.Save(Settings);
        RebuildFavorites();
        StatusMessage = $"Pinned “{node.Name}”.";
    }

    /// <summary>
    /// Moves a favourite up or down. The list is rebuilt from settings afterwards, so what is on screen is
    /// always what was stored rather than a separately-maintained copy of it.
    /// </summary>
    public void MoveFavorite(TreeNodeViewModel? node, int delta)
    {
        if (node?.Favorite is null) return;
        if (!Favorites.Move(Settings, FavoritesDomain, node.Favorite, delta)) return;
        _settingsStore.Save(Settings);
        RebuildFavorites();

        // Keep the row the operator was acting on selected, so a second Move up moves the same favourite
        // again instead of whatever has taken its place. Suppressed, because re-selecting it is not a
        // request to open it again.
        var moved = _favoritesRoot?.Children.FirstOrDefault(c => c.Favorite?.SameAs(node.Favorite) == true);
        if (moved is null) return;
        _suppressNodeLoad = true;
        try
        {
            SelectedNode = moved;
            moved.IsSelected = true;
        }
        finally { _suppressNodeLoad = false; }
    }

    /// <summary>Unpins a favourite. Only the shortcut goes; the object it pointed at is untouched.</summary>
    public void UnpinNode(TreeNodeViewModel? node)
    {
        if (node?.Favorite is null) return;
        if (!Favorites.Remove(Settings, FavoritesDomain, node.Favorite)) return;
        _settingsStore.Save(Settings);
        RebuildFavorites();
        StatusMessage = $"Unpinned “{node.Name}”.";
    }
    public ObjectListViewModel List { get; }
    public EditPaneViewModel Edit { get; }

    /// <summary>The Entra ID (cloud) object list, shown when a cloud tree node is selected.</summary>
    public CloudObjectListViewModel Cloud { get; }

    /// <summary>True when a cloud tree node is selected (show the cloud list instead of the on-prem panes).</summary>
    [ObservableProperty] private bool _isCloudView;
    public bool IsAdView => !IsCloudView;

    /// <summary>Saved scenarios, each carrying a command that runs it on the current selection.</summary>
    public ObservableCollection<ScenarioMenuItem> ScenarioMenuItems { get; } = new();

    [ObservableProperty] private TreeNodeViewModel? _selectedNode;
    [ObservableProperty] private string _connectedInfo = string.Empty;
    [ObservableProperty] private string _statusMessage = "Ready.";
    [ObservableProperty] private EditPaneDock _editDock = EditPaneDock.Right;

    /// <summary>True once bound to on-prem AD. The app runs without it (cloud-only); a warning bar shows when false.</summary>
    [ObservableProperty] private bool _adConnected;

    /// <summary>Non-empty drives the yellow "not connected to on-prem AD" warning bar; cleared once connected.</summary>
    [ObservableProperty] private string _adWarning = string.Empty;

    /// <summary>
    /// Warning-bar text when the Entra ID sign-in is missing or no longer works. Empty means nothing is
    /// wrong, or that cloud was never set up here — see <see cref="CloudSignIn.Warning"/>.
    /// </summary>
    [ObservableProperty] private string _cloudWarning = string.Empty;

    /// <summary>
    /// Whether the cloud bar offers a Sign in… button. False when the check could not be completed:
    /// signing in cannot fix a network that is down.
    /// </summary>
    [ObservableProperty] private bool _canSignInToCloud;

    // Selection-driven flags so the right-click menu can show only the relevant account actions.
    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private bool _selectionHasDisabled;
    [ObservableProperty] private bool _selectionHasEnabled;
    [ObservableProperty] private bool _selectionHasUsers;
    // Reset Password is the one selection action that is single-target by design. Resetting several
    // passwords at once needs its own confirmation and its own report of which secrets went where,
    // and that is a feature, not a menu entry (audit P8).
    [ObservableProperty] private bool _selectionIsOneUser;
    /// <summary>Rename acts on exactly one user or group.</summary>
    [ObservableProperty] private bool _selectionCanRename;

    /// <summary>
    /// What the toolbar shows, built from the operator's chosen ids (audit T1). Rebuilt rather than
    /// filtered in the view, because an item's SCOPE decides whether it belongs in the current view at
    /// all — the hand-written toolbar did the same thing with a Visibility binding per button.
    /// </summary>
    public ObservableCollection<ToolbarButtonViewModel> ToolbarItems { get; } = new();
    [ObservableProperty] private bool _selectionHasGroups;
    [ObservableProperty] private bool _hasScenarios;

    public bool EditDockRight => EditDock == EditPaneDock.Right;
    public bool EditDockBottom => EditDock == EditPaneDock.Bottom;

    public MainViewModel(IDirectoryService directory, IDialogService dialogs, IScenarioStore scenarios,
        ISettingsStore settingsStore, AppSettings settings, IGraphService graph, IExchangeService exchange,
        ICredentialStore credentials, ISavedSearchStore savedSearches,
        ReferenceMaintenance? groupLinks = null)
    {
        _directory = directory;
        _dialogs = dialogs;
        _scenarios = scenarios;
        _settingsStore = settingsStore;
        _graph = graph;
        _exchange = exchange;
        _credentials = credentials;
        _savedSearches = savedSearches;
        _groupLinks = groupLinks;
        Settings = settings;
        _editDock = Enum.TryParse<EditPaneDock>(settings.EditDock, out var dock) ? dock : EditPaneDock.Right;

        List = new ObjectListViewModel(directory, SetError, settingsStore, settings);
        Edit = new EditPaneViewModel(directory, dialogs, SetError, graph, exchange);
        Cloud = new CloudObjectListViewModel(graph, exchange, dialogs, settingsStore, settings);

        List.SelectionChanged += (_, row) => _ = OnListSelectionChangedAsync(row);

        ReloadScenarios();
        RebuildToolbar();

        // Double-click a row → open it in its own editor window; refresh the list when it changes.
        List.OpenRequested += (_, row) =>
            _dialogs.OpenObjectEditor(row.DistinguishedName, row.Type, row.Name, () => _ = List.ReloadAsync());

        // Double-click a cloud row → open its read-only properties window.
        Cloud.OpenRequested += (_, row) => _dialogs.ShowCloudObjectProperties(row);
        // Delete from the keyboard goes through the same command as the menu and the context menu, so it
        // gets the same confirmation. Scoped to the list rather than the window: a plain ListBox or
        // TreeView does not handle Delete, so a window-level binding would also fire while the operator
        // was browsing the tree. (Text boxes are safe either way -- they always mark Delete handled.)
        List.DeleteRequested += (_, _) => { if (DeleteSelectedCommand.CanExecute(null)) DeleteSelectedCommand.Execute(null); };

        // …except a distribution group, whose membership is what the app can actually manage today. Exchange
        // addresses it by primary SMTP, and the row's Id may be the Entra object id, so pass the address.
        Cloud.MembersRequested += (_, row) =>
        {
            var smtp = row.Get("primarySmtpAddress");
            if (string.IsNullOrWhiteSpace(smtp))
            {
                SetError($"“{row.DisplayName}” has no primary SMTP address, so Exchange can't address it.");
                return;
            }
            _dialogs.ShowDistributionGroupMembers(smtp, row.DisplayName,
                string.Equals(row.Get("dirSynced"), "Synced", StringComparison.OrdinalIgnoreCase));
            // No reload afterwards: the list carries no membership column, so nothing on screen changed, and a
            // reload is a full capped sweep on a channel that serialises every call.
        };

        // When the edit pane commits a change (disable, attribute edit, group/member change),
        // refresh the list so it reflects the change (e.g. the greyed-out disabled state).
        Edit.ObjectChanged += () => _ = List.ReloadAsync();
        Edit.ChangeLogSaved += path => StatusMessage = $"Log of the changes saved to {path}.";
        Edit.DnChanged += (oldDn, newDn, isGroup) => _ = RetargetMovedAsync(oldDn, newDn, isGroup);
    }

    /// <summary>
    /// On launch: attempt a silent on-prem connection from the saved profile + stored credentials, then
    /// build the UI. A failure (or no saved connection) is non-fatal — the app continues in cloud-only
    /// mode with a warning bar; the user can connect later via Settings.
    /// </summary>
    public async Task StartupAsync()
    {
        await TryAutoConnectAsync();
        Initialize();
        // After the on-prem attempt, not before: that one is what most sessions are waiting on, and the
        // cloud check costs a round trip to the token endpoint.
        await CheckCloudSignInAsync();
    }

    /// <summary>
    /// Asks whether the saved Entra ID sign-in still works, and puts the answer in the warning bar.
    /// </summary>
    /// <remarks>
    /// Silent: it never opens a browser. Run at startup and again whenever Settings closes, because
    /// signing in or out there is exactly what changes the answer.
    /// </remarks>
    public async Task CheckCloudSignInAsync()
    {
        CloudSignInCheck check;
        try { check = await _graph.CheckSignInAsync(); }
        catch (Exception ex)
        {
            // The check must never be the thing that breaks startup.
            AppLog.Instance.Warn("The Entra ID sign-in check failed: " + ex.Message);
            check = new CloudSignInCheck(CloudSignInState.CheckFailed, null, ex.Message);
        }
        CloudWarning = CloudSignIn.Warning(check);
        CanSignInToCloud = CloudSignIn.CanSignIn(check);
    }

    /// <summary>The bar's Sign in… button: Settings, open on the page that does it.</summary>
    [RelayCommand]
    private void SignInToCloud()
    {
        _dialogs.ShowSettings(RefreshAfterReconnect, SettingsTabs.Cloud);
        EnsureCloudRoot();
        ReconfigureExchange();
        RebuildToolbar();
        _ = CheckCloudSignInAsync();
    }

    /// <summary>Best-effort silent reconnect using the last successful profile and a saved credential.</summary>
    private async Task TryAutoConnectAsync()
    {
        var s = Settings;
        if (string.IsNullOrWhiteSpace(s.LastDomainFqdn) || string.IsNullOrWhiteSpace(s.LastPrimaryDc))
            return; // never connected before — nothing to retry
        try
        {
            var cred = _credentials.TryLoad(s.LastDomainFqdn!);
            if (cred is null) return; // no saved password — can't connect without prompting

            var profile = new ConnectionProfile
            {
                DomainFqdn = s.LastDomainFqdn!,
                PrimaryDc = s.LastPrimaryDc!,
                FallbackDcs = new List<string>(s.LastFallbackDcs),
                UseLdaps = s.LastUseLdaps,
                Username = cred.Username,
                SaveCredentials = true,
            };
            StatusMessage = $"Connecting to {profile.DomainFqdn}…";
            await _directory.ConnectAsync(profile, cred.Password);
        }
        catch (Exception ex)
        {
            AppLog.Instance.Warn("Automatic on-prem connection on startup failed: " + ex.Message);
        }
    }

    /// <summary>Builds the tree. Works whether or not on-prem AD is connected (cloud-only is supported).</summary>
    public void Initialize()
    {
        RootNodes.Clear();
        // Every cached root has to go with the nodes. _favoritesRoot was missed, so RebuildFavorites took
        // its "already have one" path, skipped the Insert, and repopulated a node that was no longer in the
        // tree: the Favourites section vanished after a reconnect and pin/unpin went on quietly editing the
        // orphan — saving correctly, changing nothing on screen — until the app was restarted.
        _cloudRoot = null;
        _exchangeRoot = null;
        _favoritesRoot = null;

        if (_directory.IsConnected)
        {
            var root = new TreeNodeViewModel(_directory.GetRootNode(), _directory, SetError);
            RootNodes.Add(root);
            root.IsExpanded = true;
            SelectedNode = root;
            EnsureCloudRoot();
            RebuildFavorites();

            var c = _directory.Current!;
            ConnectedInfo = $"Connected to {c.Server}  •  {c.DomainFqdn}  •  {c.DefaultNamingContext}";
            AdConnected = true;
            AdWarning = string.Empty;
            StatusMessage = "Ready.";
            // Give stored group references their GUIDs while their DNs still resolve, and follow any group renamed
            // or moved since the last session. In the background: it touches only templates and scenarios.
            SweepGroupReferences();
        }
        else
        {
            EnsureCloudRoot();
            // With no on-prem tree, land on the cloud section if signed in so the app is immediately usable.
            SelectedNode = _cloudRoot;
            ConnectedInfo = "Not connected to on-prem AD";
            AdConnected = false;
            AdWarning = "Not connected to on-prem Active Directory. On-prem features are unavailable until you connect. " +
                        (_graph.IsSignedIn ? "Cloud (Entra ID) management is available." : string.Empty);
            StatusMessage = "Not connected to on-prem AD.";
        }
    }

    /// <summary>
    /// Adds (or removes) the two cloud tree roots — "Entra ID (cloud)" and "Exchange Online" — based on the
    /// current sign-in state. Both hang off the same Entra sign-in: Exchange borrows its token from it.
    ///
    /// The Exchange section is shown whenever the admin is signed in, even if Exchange itself isn't configured
    /// or PowerShell 7 / the module is missing, because those are only discoverable on first use. A missing
    /// section is indistinguishable from a bug; the list pane explains what to fix instead.
    /// </summary>
    public void EnsureCloudRoot()
    {
        if (_cloudRoot is not null) { RootNodes.Remove(_cloudRoot); _cloudRoot = null; }
        if (_exchangeRoot is not null) { RootNodes.Remove(_exchangeRoot); _exchangeRoot = null; }
        if (!_graph.IsSignedIn) return;

        var children = new[]
        {
            new TreeNodeViewModel(CloudNodeKind.Users, "Users", _directory, SetError),
            new TreeNodeViewModel(CloudNodeKind.Groups, "Groups", _directory, SetError),
            new TreeNodeViewModel(CloudNodeKind.Devices, "Devices", _directory, SetError),
        };
        _cloudRoot = new TreeNodeViewModel(CloudNodeKind.Tenant, "Entra ID (cloud)", _directory, SetError, children)
        {
            IsExpanded = true,
        };
        RootNodes.Add(_cloudRoot);

        var exchangeChildren = new[]
        {
            new TreeNodeViewModel(CloudNodeKind.Mailboxes, "Mailboxes", _directory, SetError),
            new TreeNodeViewModel(CloudNodeKind.DistributionGroups, "Distribution groups", _directory, SetError),
        };
        _exchangeRoot = new TreeNodeViewModel(CloudNodeKind.Exchange, "Exchange Online", _directory, SetError, exchangeChildren)
        {
            IsExpanded = true,
        };
        RootNodes.Add(_exchangeRoot);
    }

    partial void OnIsCloudViewChanged(bool value)
    {
        OnPropertyChanged(nameof(IsAdView));
        // Both have keyboard shortcuts and no menu item in the cloud view to grey out for them.
        NewUserCommand.NotifyCanExecuteChanged();
        AdvancedSearchCommand.NotifyCanExecuteChanged();
        ShowDeletedObjectsCommand.NotifyCanExecuteChanged();
        RebuildToolbar();   // on-prem-only buttons do not belong in the cloud view
    }

    partial void OnSelectedNodeChanged(TreeNodeViewModel? value)
    {
        // FIRST, and before every early return below: the menu-bar items that act on the tree selection have
        // to follow it even when the selection is cleared, or to a cloud node that offers none of them.
        NotifyNodeCommands();

        if (value is null) return;

        if (value.CloudKind is { } kind)
        {
            IsCloudView = true;
            // The caller is about to load this list itself, with a search seeded; don't race it with an
            // unseeded load of the same mode on a channel where a redundant fetch is expensive.
            if (_suppressNodeLoad) return;
            // Every cloud node kind is listed explicitly: the fall-through would quietly show the Entra Users
            // list, so a section added without a case here would look like it works rather than failing.
            switch (kind)
            {
                case CloudNodeKind.Tenant:
                case CloudNodeKind.Users: _ = Cloud.LoadAsync(CloudListMode.Users); break;
                case CloudNodeKind.Groups: _ = Cloud.LoadAsync(CloudListMode.Groups); break;
                case CloudNodeKind.Devices: _ = Cloud.LoadAsync(CloudListMode.Devices); break;
                case CloudNodeKind.Exchange:
                case CloudNodeKind.Mailboxes: _ = Cloud.LoadAsync(CloudListMode.Mailboxes); break;
                case CloudNodeKind.DistributionGroups: _ = Cloud.LoadAsync(CloudListMode.DistributionGroups); break;
            }
            return;
        }

        IsCloudView = false;

        // The Favourites row holds pins; it is not somewhere to navigate to.
        if (value is { IsFavoritesRoot: true }) return;

        // Reordering re-selects the row it moved, which lands here. Activating a favourite means loading a
        // container or running a saved search, and neither is worth doing again just because the pin moved
        // one place up the list.
        if (value is { IsFavorite: true }) { if (!_suppressNodeLoad) _ = OpenFavoriteAsync(value); return; }

        if (value is { IsPlaceholder: false })
            _ = List.LoadContainerAsync(value.DistinguishedName);
    }

    partial void OnEditDockChanged(EditPaneDock value)
    {
        OnPropertyChanged(nameof(EditDockRight));
        OnPropertyChanged(nameof(EditDockBottom));
        Settings.EditDock = value.ToString();
        _settingsStore.Save(Settings);
    }

    /// <summary>Persists the current settings (called by the window when sizes change / on close).</summary>
    public void SaveSettings() => _settingsStore.Save(Settings);

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsCloudView)
        {
            await Cloud.ReloadAsync();
            return;
        }

        if (SelectedNode is { IsPlaceholder: false } node)
        {
            node.Invalidate();
            await node.EnsureChildrenAsync();
        }
        await List.ReloadAsync();
    }

    [RelayCommand(CanExecute = nameof(IsAdView))]
    private void NewUser() =>
        // DirectoryDn, not DistinguishedName: with a cloud section or the Favourites row selected the latter
        // is a marker like "cloud:Users" or "fav:root", and the create would target "CN=x,fav:root".
        _dialogs.ShowNewUser(SelectedNode?.DirectoryDn, onCreated: () => _ = List.ReloadAsync());

    [RelayCommand]
    private void BulkCreateUsers() =>
        _dialogs.ShowBulkCreateUsers(SelectedNode?.DirectoryDn, onCreated: () => _ = List.ReloadAsync());

    [RelayCommand]
    private void ManageTemplates()
    {
        _dialogs.ShowTemplateEditor();
        SweepGroupReferences(); // a group added in the editor gets its GUID now, while its DN still resolves
    }

    /// <summary>After this app moves a user or group: points stored references at its new DN. Never throws.</summary>
    private Task RetargetMovedAsync(string oldDn, string newDn, bool isGroup) =>
        _groupLinks?.RetargetMovedAsync(oldDn, newDn, isGroup) ?? Task.CompletedTask;

    /// <summary>
    /// Runs the stored-group-reference sweep in the background. It never throws, and it logs what it changed and
    /// any group it could not find, so there is nothing here to await or report.
    /// </summary>
    private void SweepGroupReferences()
    {
        if (_groupLinks is null || !_directory.IsConnected) return;
        _ = _groupLinks.UpgradeAllAsync();
    }

    /// <summary>File ▸ New Cloud Group. The type defaults from whichever cloud list is showing.</summary>
    [RelayCommand]
    private void NewCloudGroup() => CreateCloudGroup(SelectedNode?.DefaultCloudGroupType);

    /// <summary>
    /// Opens the New Cloud Group dialog and, on success, reloads the list the group actually landed in.
    ///
    /// Only that one list: a group created through Exchange is readable from Exchange immediately but takes a
    /// while to reach the Entra ID list, and a Microsoft 365 group created through Graph takes far longer still
    /// to provision its mailbox. Reloading the other side would show the operator an absence and read as failure.
    /// </summary>
    public void CreateCloudGroup(CloudGroupType? initialType)
    {
        if (_dialogs.ShowNewCloudGroup(initialType) is not { } created) return;

        var target = created.FromExchange ? CloudListMode.DistributionGroups : CloudListMode.Groups;
        IsCloudView = true;
        SelectTreeNode(created.FromExchange ? CloudNodeKind.DistributionGroups : CloudNodeKind.Groups);
        _ = ShowCreatedCloudGroupAsync(target, created.Id, created.Name, created.FromExchange);
    }

    /// <summary>
    /// Loads the list the new group landed in, searching for it by name so it is actually on screen, and says
    /// plainly when it isn't yet. Only that one list is loaded: a group created in Exchange takes a while to
    /// reach the Entra ID list, and reloading the other side would show an absence that reads as failure.
    /// </summary>
    private async Task ShowCreatedCloudGroupAsync(CloudListMode target, string id, string name, bool fromExchange)
    {
        var where = fromExchange ? "Exchange Online" : "Entra ID";
        try
        {
            await Cloud.LoadAsync(target, name);
            StatusMessage = Cloud.SelectRowById(id)
                ? $"Created “{name}” in {where}."
                // Both backends need a moment before a new object is returned by a query, and the Exchange
                // lists are capped, so absence here is expected rather than a sign the create failed.
                : $"Created “{name}” in {where}, but it isn't listed yet — refresh in a moment.";
        }
        catch (Exception ex)
        {
            SetError($"“{name}” was created in {where}, but the list couldn't be refreshed: {ex.Message}");
        }
    }

    /// <summary>
    /// Moves the tree selection onto a cloud section. Assigns <see cref="SelectedNode"/> FIRST and then the
    /// node's own flag, matching the other tree-selection call sites: the flag alone round-trips through the
    /// TreeViewItem back into SelectedNode and would start a second, unseeded load of the same list.
    /// </summary>
    private void SelectTreeNode(CloudNodeKind kind)
    {
        var node = RootNodes.SelectMany(r => r.Children).FirstOrDefault(c => c.CloudKind == kind);
        if (node is null) return;
        _suppressNodeLoad = true;
        try
        {
            SelectedNode = node;
            node.IsSelected = true;
        }
        finally { _suppressNodeLoad = false; }
    }

    /// <summary>
    /// Tools ▸ Deleted Objects… — a read-only view of what has been deleted from the domain, and of
    /// whether the AD Recycle Bin is on at all.
    /// </summary>
    /// <remarks>
    /// On-prem only: there is no Entra equivalent reachable through this app, and Entra's own deleted-items
    /// view is a different feature with a different lifetime.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(IsAdView))]
    private void ShowDeletedObjects() => _dialogs.ShowDeletedObjects();

    /// <summary>
    /// Right-click the toolbar ▸ Customise Toolbar… Opens the same Settings page the menu route opens;
    /// it exists because right-clicking the thing you want to change is where a Windows user looks
    /// first, and finding nothing there teaches that it cannot be changed.
    /// </summary>
    [RelayCommand]
    private void CustomiseToolbar()
    {
        _dialogs.ShowSettings(RefreshAfterReconnect, SettingsTabs.Toolbar);
        RebuildToolbar();
    }

    [RelayCommand]
    private void OpenSettings()
    {
        _dialogs.ShowSettings(RefreshAfterReconnect);
        EnsureCloudRoot();      // a sign-in/out in Settings may have added/removed the cloud sections
        ReconfigureExchange();  // …and may have pointed the app at a different tenant
        RebuildToolbar();       // …and may have changed what is on the toolbar
        _ = CheckCloudSignInAsync(); // …and signing in or out is the whole point of the Cloud page
    }

    /// <summary>
    /// Points the Exchange Online layer at the tenant currently in settings. Without this, Exchange keeps the
    /// tenant it was given at startup and signing in to a different one needs an app restart.
    ///
    /// Runs off the UI thread: <see cref="IExchangeService.Configure"/> tears down any existing session when the
    /// tenant actually changes, and that teardown blocks on the channel's gate with no timeout — on the UI
    /// thread, with an operation in flight, it would freeze the window.
    /// </summary>
    private void ReconfigureExchange()
    {
        var tenant = Settings.EntraTenantId;
        if (string.IsNullOrWhiteSpace(tenant)) return;
        _ = Task.Run(() =>
        {
            try { _exchange.Configure(tenant!); }
            catch (Exception ex) { AppLog.Instance.Warn("Re-configuring Exchange Online after Settings failed: " + ex.Message); }
        });
    }

    // Set while a selection is being put back after Cancel, and while the unsaved prompt (and any save it starts)
    // runs: selection changes during either must not reload the pane underneath it.
    private bool _restoringSelection;
    private bool _leavingPane;

    /// <summary>
    /// Follows the list's selection into the edit pane, without losing anything unsaved in it.
    /// </summary>
    /// <remarks>
    /// <para>With nothing unsaved this is what it always was: load the selected object, or clear the pane.</para>
    /// <para>With unsaved edits:</para>
    /// <list type="bullet">
    /// <item>Re-selecting the object being edited keeps the edits. A list refresh re-selects the same object as a
    /// NEW row, and every write from the pane refreshes the list — so this is the difference between an Unlock
    /// keeping your edits and silently discarding them.</item>
    /// <item>Selecting nothing keeps the pane as it is. Nothing is lost by leaving it on screen, and the selection
    /// empties for reasons nobody chose: browsing to another OU, or the object moving out of the list.</item>
    /// <item>Selecting a different object asks: save, discard, or stay. Staying keeps the pane and puts the
    /// selection back on the object being edited, when that row is still in the list.</item>
    /// </list>
    /// <para>
    /// It yields before judging, because a refresh clears the selection and refills it in one pass — what matters
    /// is where it settled, not the empty moment in between. The yield also lets the click finish before a modal
    /// prompt appears over it.
    /// </para>
    /// </remarks>
    private async Task OnListSelectionChangedAsync(AdObjectRow? row)
    {
        UpdateSelectionState();
        if (_restoringSelection || _leavingPane) return;
        if (!Edit.HasUnsavedChanges())
        {
            if (row is not null) _ = Edit.LoadAsync(row.DistinguishedName, row.Type);
            else Edit.Clear();
            return;
        }

        await Task.Yield();
        if (_restoringSelection || _leavingPane) return;
        var target = List.SelectedRow;
        var editing = Edit.CurrentDn;
        switch (DecideFollow(Edit.HasUnsavedChanges(), editing, target?.DistinguishedName))
        {
            case PaneFollow.Keep: return;
            case PaneFollow.Clear: Edit.Clear(); return;
            case PaneFollow.Load: _ = Edit.LoadAsync(target!.DistinguishedName, target.Type); return;
        }

        bool leave;
        _leavingPane = true;
        try { leave = await Edit.ConfirmLeaveAsync(); }
        finally { _leavingPane = false; }

        if (leave)
        {
            // The selection may have moved while the prompt or the save ran; follow where it is now.
            if (List.SelectedRow is { } now) _ = Edit.LoadAsync(now.DistinguishedName, now.Type);
            else Edit.Clear();
        }
        else RestoreSelection(editing);
    }

    /// <summary>What the edit pane should do when the list selection settles.</summary>
    internal enum PaneFollow { Load, Clear, Keep, Ask }

    /// <summary>
    /// The decision behind <see cref="OnListSelectionChangedAsync"/>, kept free of the view model so it can be
    /// tested: nothing unsaved follows the selection as always; unsaved edits stay on screen when the selection
    /// empties or returns to the same object, and anything else asks.
    /// </summary>
    internal static PaneFollow DecideFollow(bool hasUnsavedChanges, string? editingDn, string? selectedDn)
    {
        if (!hasUnsavedChanges) return selectedDn is null ? PaneFollow.Clear : PaneFollow.Load;
        if (selectedDn is null) return PaneFollow.Keep;
        if (string.Equals(selectedDn, editingDn, StringComparison.OrdinalIgnoreCase)) return PaneFollow.Keep;
        return PaneFollow.Ask;
    }

    /// <summary>Puts the list selection back on <paramref name="dn"/>, without that reloading the pane.</summary>
    private void RestoreSelection(string? dn)
    {
        if (dn is null) return;
        var row = List.Rows.FirstOrDefault(r => string.Equals(r.DistinguishedName, dn, StringComparison.OrdinalIgnoreCase));
        if (row is null) return; // no longer in the list; the pane keeps the object regardless
        _restoringSelection = true;
        try { List.SelectedRow = row; }
        finally { _restoringSelection = false; }
    }

    /// <summary>
    /// Before an operation that changes objects in the list: if the one open in the edit pane is among them and
    /// has unsaved edits, the same save / discard / stay prompt. False means the operator chose to stay.
    /// </summary>
    private Task<bool> ConfirmPaneBeforeAsync(IEnumerable<AdObjectRow> rows) =>
        Edit.CurrentDn is { } dn && rows.Any(r => string.Equals(r.DistinguishedName, dn, StringComparison.OrdinalIgnoreCase))
            ? Edit.ConfirmLeaveAsync()
            : Task.FromResult(true);

    /// <summary>
    /// Empties the edit pane after an operation — unless it holds unsaved edits for an object the operation did
    /// not touch, which it used to throw away along with everything else.
    /// </summary>
    private void ReleaseEditPane(Func<string, bool> touched)
    {
        if (Edit.HasUnsavedChanges() && Edit.CurrentDn is { } dn && !touched(dn)) return;
        Edit.Clear();
    }

    /// <summary>Rebinds the UI to the (possibly new) connection after a reconnect from the Settings dialog.</summary>
    private void RefreshAfterReconnect()
    {
        try
        {
            Initialize();   // re-roots the tree; selecting the root triggers the list reload
            Edit.Clear();
            StatusMessage = ConnectedInfo;
        }
        catch (Exception ex) { SetError(DirectoryService.Friendly(ex)); }
    }

    [RelayCommand(CanExecute = nameof(IsAdView))]
    private void AdvancedSearch()
    {
        var query = _dialogs.ShowAdvancedSearch(SelectedNode?.DirectoryDn ?? string.Empty, SearchPinning());
        if (query is not null)
        {
            StatusMessage = "Showing advanced search results.";
            _ = List.LoadQueryAsync(query);
        }
    }

    [RelayCommand]
    private void BulkEdit()
    {
        var rows = List.SelectedRows.ToList();
        if (rows.Count == 0)
        {
            _dialogs.Alert("Bulk edit", "Select one or more objects in the list first.");
            return;
        }
        if (_dialogs.ShowBulkEdit(rows))
            _ = List.ReloadAsync();
    }

    [RelayCommand]
    private async Task AddSelectedToGroupsAsync()
    {
        var rows = List.SelectedRows.ToList();
        if (rows.Count == 0)
        {
            _dialogs.Alert("Add to groups", "Select one or more objects in the list first.");
            return;
        }

        var picked = _dialogs.PickGroupsHybrid("Add selected objects to groups");
        if (picked is null || picked.Count == 0) return;

        var onPrem = picked.Where(g => g.Channel == GroupChannel.OnPremAd && g.Dn is not null).ToList();
        var cloud = picked.Where(g => g.Channel == GroupChannel.EntraGraph && g.CloudId is not null).ToList();
        var exchange = picked.Where(g => g.Channel == GroupChannel.ExchangeOnline).ToList();

        var lines = new[] { $"Add {rows.Count} object(s) to {picked.Count} group(s):" }
            .Concat(picked.Select(g => $"• {g.ChannelLabel}: {g.Name}"));
        if (!_dialogs.Confirm("Confirm", $"Add {rows.Count} object(s) to the selected group(s)?", lines))
            return;

        // On-prem groups: one batched membership write across all rows.
        BulkResult? onPremResult = null;
        if (onPrem.Count > 0)
        {
            var change = new PendingChange
            {
                Op = ChangeOp.AddToGroups,
                FriendlyName = string.Join(", ", onPrem.Select(g => g.Name)),
                Values = onPrem.Select(g => g.Dn!).ToList(),
            };
            StatusMessage = "Adding selected objects to on-prem groups…";
            onPremResult = await _directory.BulkApplyAsync(rows, new[] { change });
        }

        // No cloud or Exchange groups: keep the original single-result behaviour.
        if (cloud.Count == 0 && exchange.Count == 0)
        {
            if (onPremResult is not null) _dialogs.ShowBulkResult(onPremResult);
            await List.ReloadAsync();
            StatusMessage = "Ready.";
            return;
        }

        // Cloud / Exchange groups: resolve each row's Entra twin (Graph) and mailbox identity (Exchange), then add.
        var onPremByDn = onPremResult?.Items.ToDictionary(i => i.DistinguishedName, StringComparer.OrdinalIgnoreCase);
        var combined = new List<BulkItemResult>();
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            StatusMessage = $"Adding to cloud / Exchange groups… ({i + 1}/{rows.Count})";
            var errors = new List<string>();

            if (onPremByDn is not null && onPremByDn.TryGetValue(row.DistinguishedName, out var op) && !op.Success && op.Error is not null)
                errors.Add("On-prem: " + op.Error);

            if (cloud.Count > 0)
            {
                string? cloudId = null;
                var lookupFailed = false;
                try { cloudId = await ResolveCloudIdForRowAsync(row); }
                catch (Exception ex)
                {
                    lookupFailed = true;
                    errors.Add("Couldn't check Entra ID — cloud groups skipped: " + GraphErrors.Friendly(ex));
                }
                if (!lookupFailed && cloudId is null)
                    errors.Add("Not found in Entra ID (may not be synced) — cloud groups skipped.");
                else if (cloudId is not null)
                    foreach (var g in cloud)
                    {
                        try { await _graph.AddMemberToGroupAsync(g.CloudId!, cloudId); }
                        catch (Exception ex) { errors.Add($"{g.Name}: {GraphErrors.Friendly(ex)}"); }
                    }
            }

            if (exchange.Count > 0)
            {
                var member = await ResolveExoMemberIdentityForRowAsync(row);
                if (string.IsNullOrWhiteSpace(member))
                    errors.Add("No mailbox/recipient identity (only users/mail-enabled groups) — Exchange distribution groups skipped.");
                else
                    foreach (var g in exchange)
                    {
                        var groupId = !string.IsNullOrWhiteSpace(g.Smtp) ? g.Smtp! : (g.CloudId ?? g.Name);
                        try { await _exchange.AddDistributionGroupMemberAsync(groupId, member!); }
                        catch (Exception ex) { errors.Add($"{g.Name} (Exchange): {ex.Message}"); }
                    }
            }

            combined.Add(new BulkItemResult(row.DistinguishedName, row.Name, errors.Count == 0, errors.Count == 0 ? null : string.Join("; ", errors)));
        }

        _dialogs.ShowBulkResult(new BulkResult(combined));
        await List.ReloadAsync();
        StatusMessage = "Ready.";
    }

    /// <summary>Resolves an on-prem list row to its Entra (cloud) object id; null if not synced/found.</summary>
    /// <remarks>
    /// Failures are deliberately NOT caught here. "No Entra twin" is a null return; a FAILED lookup is an
    /// exception. Collapsing the two made a throttled request read as "not synced" while every cloud group
    /// was silently skipped, so the caller tells them apart.
    /// </remarks>
    private async Task<string?> ResolveCloudIdForRowAsync(AdObjectRow row)
    {
        switch (row.Type)
        {
            case AdObjectType.User:
                var upn = row.Get("userPrincipalName");
                if (string.IsNullOrWhiteSpace(upn)) upn = await LoadCorrelationAsync(row.DistinguishedName, "userPrincipalName", formatted: false);
                return string.IsNullOrWhiteSpace(upn) ? null : (await _graph.GetUserByUpnAsync(upn))?.Id;
            case AdObjectType.Computer:
                return string.IsNullOrWhiteSpace(row.Name) ? null : (await _graph.GetDevicesByComputerAsync(row.Name, null)).FirstOrDefault()?.Id;
            case AdObjectType.Group:
                var sid = await LoadCorrelationAsync(row.DistinguishedName, "objectSid", formatted: true); // formatted S-1-5-…
                return string.IsNullOrWhiteSpace(sid) ? null : (await _graph.GetGroupByOnPremSidAsync(sid))?.Id;
            default:
                return null;
        }
    }

    /// <summary>Resolves the recipient identity Exchange Online should treat as a distribution-group member for
    /// a list row: a user's UPN, or a group's primary SMTP. Null for objects that can't be a member (e.g. computers).</summary>
    private async Task<string?> ResolveExoMemberIdentityForRowAsync(AdObjectRow row)
    {
        switch (row.Type)
        {
            case AdObjectType.User:
                var upn = row.Get("userPrincipalName");
                return string.IsNullOrWhiteSpace(upn)
                    ? await LoadCorrelationAsync(row.DistinguishedName, "userPrincipalName", formatted: false)
                    : upn;
            case AdObjectType.Group:
                return await LoadCorrelationAsync(row.DistinguishedName, "mail", formatted: false);
            default:
                return null;
        }
    }

    /// <summary>Loads one correlation attribute (raw or display-formatted) from an on-prem object; null if absent.</summary>
    private async Task<string?> LoadCorrelationAsync(string dn, string ldapName, bool formatted)
    {
        var attrs = await _directory.LoadObjectAsync(dn);
        var a = attrs.FirstOrDefault(x => string.Equals(x.LdapName, ldapName, StringComparison.OrdinalIgnoreCase));
        if (a is null) return null;
        var vals = formatted ? a.DisplayValues : a.RawValues;
        return vals.Count > 0 ? vals[0] : null;
    }

    // --- Right-click / context actions (operate on the current selection) ---

    // These are gated so a MENU-BAR item can be disabled rather than silently doing nothing. The context
    // menu hides them instead, which is right there — it is a menu about one object — but a menu bar has to
    // show the whole vocabulary and grey out what does not apply right now (audit rule 1).
    [RelayCommand(CanExecute = nameof(SelectionHasDisabled))] private Task EnableSelectedAsync() => SetEnabledSelectedAsync(true);
    [RelayCommand(CanExecute = nameof(SelectionHasEnabled))] private Task DisableSelectedAsync() => SetEnabledSelectedAsync(false);

    private async Task SetEnabledSelectedAsync(bool enable)
    {
        var verb = enable ? "Enable" : "Disable";
        var rows = SelectedRowsOrSingle()
            .Where(r => r.Type is AdObjectType.User or AdObjectType.Computer).ToList();
        if (rows.Count == 0) { _dialogs.Alert(verb, "Select one or more user or computer accounts first."); return; }

        var lines = new[] { $"{verb} {rows.Count} account(s):" }.Concat(rows.Select(r => "• " + r.Name));
        if (!_dialogs.Confirm(verb, $"{verb} {rows.Count} account(s)?", lines)) return;

        StatusMessage = $"{verb} {rows.Count} account(s)…";
        var result = await _directory.BulkApplyAsync(rows, new[] { new PendingChange { Op = enable ? ChangeOp.Enable : ChangeOp.Disable } });
        await List.ReloadAsync();
        ReportBulk(result, enable ? "Enabled" : "Disabled");
    }

    [RelayCommand(CanExecute = nameof(SelectionHasUsers))]
    private async Task UnlockSelectedAsync()
    {
        var rows = SelectedRowsOrSingle().Where(r => r.Type == AdObjectType.User).ToList();
        if (rows.Count == 0) { _dialogs.Alert("Unlock", "Select one or more user accounts first."); return; }
        if (!_dialogs.Confirm("Unlock", $"Unlock {rows.Count} account(s)?", rows.Select(r => "• " + r.Name))) return;

        var ok = 0;
        var errors = new List<string>();
        foreach (var r in rows)
        {
            try { await _directory.UnlockAccountAsync(r.DistinguishedName); ok++; }
            catch (Exception ex) { errors.Add($"{r.Name}: {DirectoryService.Friendly(ex)}"); }
        }
        await List.ReloadAsync();
        if (errors.Count > 0) _dialogs.Alert("Unlock", $"Unlocked {ok}; {errors.Count} failed:\n" + string.Join("\n", errors));
        else StatusMessage = $"Unlocked {ok} account(s).";
    }

    /// <summary>
    /// Resets the password of the one selected user. Deliberately refuses a multi-selection rather than
    /// looping: every reset produces a secret that has to reach a different person, and a bulk version
    /// would need the post-run report that Bulk Create Users has. Until that exists, one at a time.
    /// </summary>
    [RelayCommand(CanExecute = nameof(SelectionIsOneUser))]
    private async Task ResetPasswordSelectedAsync()
    {
        var rows = SelectedRowsOrSingle();
        if (rows.Count != 1 || rows[0].Type != AdObjectType.User)
        {
            _dialogs.Alert("Reset password", "Select exactly one user account first.");
            return;
        }

        var row = rows[0];
        var request = _dialogs.PromptPasswordReset(row.Name);
        if (request is null) return; // cancelled

        // The password itself is never echoed back, here or in the log.
        var lines = new List<string> { "Set a new password" };
        if (request.MustChangeAtNextLogon) lines.Add("Require a password change at next logon");
        if (request.Unlock) lines.Add("Unlock the account");
        if (!_dialogs.Confirm("Reset password", $"Reset the password for \u201c{row.Name}\u201d?", lines)) return;

        try
        {
            await _directory.ResetPasswordAsync(
                row.DistinguishedName, request.Password, request.MustChangeAtNextLogon, request.Unlock);
            await List.ReloadAsync();
            StatusMessage = $"Reset the password for {row.Name}.";
        }
        catch (Exception ex)
        {
            _dialogs.Alert("Reset password", $"{row.Name}: {DirectoryService.Friendly(ex)}");
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task MoveSelectedToOuAsync()
    {
        var rows = SelectedRowsOrSingle();
        if (rows.Count == 0) { _dialogs.Alert("Move", "Select one or more objects first."); return; }

        var target = _dialogs.PickContainer(DirectoryService.ParentDn(rows[0].DistinguishedName));
        if (target is null) return;
        await MoveRowsToOuAsync(rows, target);
    }

    /// <summary>
    /// Rename… on the selected user or group (list right-click, Action menu, toolbar). The dialog does the work;
    /// this deals with the edit pane first if it holds that object, and shows the result afterwards.
    /// </summary>
    [RelayCommand(CanExecute = nameof(SelectionCanRename))]
    private async Task RenameSelectedAsync()
    {
        var rows = SelectedRowsOrSingle();
        if (rows.Count != 1 || rows[0].Type is not (AdObjectType.Group or AdObjectType.User))
        {
            _dialogs.Alert("Rename", "Select one user or group to rename.");
            return;
        }
        var row = rows[0];
        // The rename writes names the pane may be editing, and changes the object's DN.
        if (!await ConfirmPaneBeforeAsync(rows)) return;

        // Both outcomes reduce to the same four facts: the DN now, whether it finished, the name now, and why not.
        (string Dn, bool Succeeded, string Name, string? Error)? result;
        if (row.Type == AdObjectType.Group)
            result = _dialogs.ShowRenameGroup(new GroupRenameSource(GroupRenameOrigin.OnPremDn, row.DistinguishedName, row.Name))
                is { } g ? (g.Identity, g.Succeeded, g.ActualName, g.Error) : null;
        else
            result = _dialogs.ShowRenameUser(new UserRenameSource(UserRenameOrigin.OnPremDn, row.DistinguishedName, row.Name))
                is { } u ? (u.Dn, u.Succeeded, u.ActualName, u.Error) : null;
        if (result is not { } outcome) return;

        // The pane follows the object to its new DN rather than going blank.
        if (string.Equals(Edit.CurrentDn, row.DistinguishedName, StringComparison.OrdinalIgnoreCase))
            await Edit.LoadAsync(outcome.Dn, row.Type);
        await List.ReloadAsync();
        StatusMessage = outcome.Succeeded
            ? $"Renamed “{row.Name}” to “{outcome.Name}”."
            : $"The rename of “{row.Name}” did not finish: {outcome.Error}";
    }

    /// <summary>Moves the given rows into <paramref name="targetOuDn"/> (used by the command and by tree drag-and-drop).</summary>
    public async Task MoveRowsToOuAsync(IReadOnlyList<AdObjectRow> rows, string targetOuDn)
    {
        // Skip anything already directly under the target so a no-op move can't error.
        var toMove = rows.Where(r => !string.Equals(
            DirectoryService.ParentDn(r.DistinguishedName), targetOuDn, StringComparison.OrdinalIgnoreCase)).ToList();
        if (toMove.Count == 0) { _dialogs.Alert("Move", "The selected object(s) are already in that OU."); return; }

        // Moving the object open in the edit pane changes its DN, so its unsaved edits are dealt with first.
        if (!await ConfirmPaneBeforeAsync(toMove)) return;

        var lines = new[] { $"Move {toMove.Count} object(s) to:", "• " + targetOuDn, string.Empty }
            .Concat(toMove.Select(r => $"   {r.Type}: {r.Name}"));
        if (!_dialogs.Confirm("Move objects", $"Move {toMove.Count} object(s) to another OU?", lines)) return;

        var ok = 0;
        var errors = new List<string>();
        foreach (var r in toMove)
        {
            try
            {
                var newDn = await _directory.MoveObjectAsync(r.DistinguishedName, targetOuDn);
                ok++;
                if (r.Type is AdObjectType.Group or AdObjectType.User)
                    await RetargetMovedAsync(r.DistinguishedName, newDn, r.Type == AdObjectType.Group);
            }
            catch (Exception ex) { errors.Add($"{r.Name}: {DirectoryService.Friendly(ex)}"); }
        }
        ReleaseEditPane(dn => toMove.Any(r => string.Equals(r.DistinguishedName, dn, StringComparison.OrdinalIgnoreCase)));
        await List.ReloadAsync();
        if (errors.Count > 0) _dialogs.Alert("Move", $"Moved {ok}; {errors.Count} failed:\n" + string.Join("\n", errors));
        else StatusMessage = $"Moved {ok} object(s).";
    }

    /// <summary>Opens the basic-properties dialog for an OU/container tree node (right-click ▸ Properties).</summary>
    // --- The selected tree node, as commands ------------------------------------------------------
    //
    // These wrap methods the tree's context menu has always called through click handlers. Click handlers
    // are why audit findings P2 and P3 went unnoticed for so long: a surface wired that way is invisible to
    // anything that searches for commands, so Favourites and OU management looked — to any audit, and to
    // any operator who did not happen to right-click the tree — as though they did not exist.
    //
    // The context menu keeps calling the same methods with the node it was opened on. These act on the
    // SELECTED node, which is what a menu-bar item means. Both routes, one implementation.

    /// <summary>True when the tree selection can be pinned to Favourites.</summary>
    public bool CanPinSelectedNode => SelectedNode?.CanPin == true;

    /// <summary>True when the tree selection is itself a pinned favourite.</summary>
    public bool SelectedNodeIsFavorite => SelectedNode?.IsFavorite == true;

    /// <summary>True when an OU can be created beneath the tree selection.</summary>
    public bool CanCreateOuHere => SelectedNode?.CanCreateChildOu == true;

    /// <summary>True when the tree selection is an OU — the only node kind with properties or a delete.</summary>
    public bool SelectedNodeIsOu => SelectedNode?.IsOrganizationalUnit == true;

    [RelayCommand(CanExecute = nameof(CanPinSelectedNode))]
    private void PinSelectedNode() => PinNode(SelectedNode);

    [RelayCommand(CanExecute = nameof(SelectedNodeIsFavorite))]
    private void UnpinSelectedNode() => UnpinNode(SelectedNode);

    [RelayCommand(CanExecute = nameof(SelectedNodeIsFavorite))]
    private void MoveSelectedFavoriteUp() => MoveFavorite(SelectedNode, -1);

    [RelayCommand(CanExecute = nameof(SelectedNodeIsFavorite))]
    private void MoveSelectedFavoriteDown() => MoveFavorite(SelectedNode, +1);

    [RelayCommand(CanExecute = nameof(CanCreateOuHere))]
    private Task CreateOuHereAsync() => CreateOuUnderAsync(SelectedNode);

    [RelayCommand(CanExecute = nameof(SelectedNodeIsOu))]
    private void SelectedNodeProperties() => ShowNodeProperties(SelectedNode);

    [RelayCommand(CanExecute = nameof(SelectedNodeIsOu))]
    private Task DeleteSelectedOuAsync() => DeleteOuAsync(SelectedNode);

    /// <summary>Re-evaluates everything that depends on which tree node is selected.</summary>
    private void NotifyNodeCommands()
    {
        OnPropertyChanged(nameof(CanPinSelectedNode));
        OnPropertyChanged(nameof(SelectedNodeIsFavorite));
        OnPropertyChanged(nameof(CanCreateOuHere));
        OnPropertyChanged(nameof(SelectedNodeIsOu));
        PinSelectedNodeCommand.NotifyCanExecuteChanged();
        UnpinSelectedNodeCommand.NotifyCanExecuteChanged();
        MoveSelectedFavoriteUpCommand.NotifyCanExecuteChanged();
        MoveSelectedFavoriteDownCommand.NotifyCanExecuteChanged();
        CreateOuHereCommand.NotifyCanExecuteChanged();
        SelectedNodePropertiesCommand.NotifyCanExecuteChanged();
        DeleteSelectedOuCommand.NotifyCanExecuteChanged();
    }

    public void ShowNodeProperties(TreeNodeViewModel? node)
    {
        if (node is null || !node.IsContainerNode || string.IsNullOrWhiteSpace(node.DistinguishedName)) return;
        _dialogs.ShowOuProperties(node.DistinguishedName, node.Name);
    }

    /// <summary>Creates a new OU under the right-clicked container (right-click ▸ "Create OU here…"), then refreshes
    /// the parent in the tree, expands it, and selects the new OU.</summary>
    public async Task CreateOuUnderAsync(TreeNodeViewModel? node)
    {
        if (node is null || !node.CanCreateChildOu || string.IsNullOrWhiteSpace(node.DistinguishedName)) return;

        var newDn = _dialogs.ShowNewOu(node.DistinguishedName);
        if (string.IsNullOrWhiteSpace(newDn)) return; // cancelled

        // Reload the parent's children so the new OU appears, expand to show it, and select it.
        node.Invalidate();
        await node.EnsureChildrenAsync();
        node.IsExpanded = true;
        var created = node.Children.FirstOrDefault(c => string.Equals(c.DistinguishedName, newDn, StringComparison.OrdinalIgnoreCase));
        if (created is not null)
        {
            SelectedNode = created;      // loads the new OU's contents in the list pane
            created.IsSelected = true;   // and highlights it in the tree (two-way IsSelected binding)
        }
        StatusMessage = created is not null ? $"Created OU “{created.Name}”." : "Created OU.";
    }

    /// <summary>The membership suffix shown against a group in the delete confirmation. Never claims "0 members"
    /// for a read that couldn't be confirmed — an empty group and an unreadable one look identical over LDAP.</summary>
    private string MembershipNote(AdObjectRow row)
    {
        if (row.Type != AdObjectType.Group) return string.Empty;
        if (!_pendingDeleteMembership.TryGetValue(row.DistinguishedName, out var m))
            return "  — membership could NOT be read";
        if (m.Truncated) return $"  — at least {m.Members.Count} member(s); the full list could NOT be read";
        if (m.Unconfirmed) return "  — membership NOT readable with your permissions (the group is not empty)";
        return m.Members.Count == 0 ? "  — no members" : $"  — {m.Members.Count} member(s)";
    }

    /// <summary>Membership gathered for the delete currently being confirmed (keyed by DN).</summary>
    private Dictionary<string, GroupMembersResult> _pendingDeleteMembership = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates a group under the right-clicked container (tree right-click ▸ "New Group here…").</summary>
    public Task CreateGroupUnderAsync(TreeNodeViewModel? node)
    {
        if (node is null || !node.IsContainerNode || string.IsNullOrWhiteSpace(node.DistinguishedName))
            return Task.CompletedTask;
        return CreateGroupInAsync(node.DistinguishedName);
    }

    /// <summary>File ▸ New Group… — pre-fills the tree's selected container when there is one; the dialog itself
    /// lets the operator browse for the target OU, so no prior selection is required.</summary>
    [RelayCommand]
    private Task NewGroupAsync() =>
        CreateGroupInAsync(SelectedNode is { IsContainerNode: true } node ? node.DistinguishedName : null);

    /// <summary>Shows the New Group dialog (optionally pre-filled with a target container), then brings the new
    /// group into view. Groups are list objects, not tree nodes, so the refresh loads the group's parent container
    /// into the list and selects the new row.</summary>
    private async Task CreateGroupInAsync(string? parentDn)
    {
        var newDn = _dialogs.ShowNewGroup(parentDn);
        if (string.IsNullOrWhiteSpace(newDn)) return; // cancelled

        // Refresh against the container the group ACTUALLY landed in — the operator may have browsed to a
        // different OU inside the dialog, so the DN we passed in isn't necessarily the parent.
        var actualParent = DirectoryService.ParentDn(newDn);
        if (!string.IsNullOrWhiteSpace(actualParent))
        {
            // Right-click never moves the tree selection, so point the tree at the same container the list is
            // about to show. Otherwise the tree highlights one OU while the list shows another, and clicking the
            // highlighted node raises no selection change to recover with.
            if (FindNodeByDn(actualParent) is { IsPlaceholder: false } parentNode && !ReferenceEquals(SelectedNode, parentNode))
            {
                SelectedNode = parentNode;
                parentNode.IsSelected = true;
            }
            // The new group has to be visible to be selected: widen a Users/Computers "Show:" filter (an advanced
            // search leaves it pinned to its object type) and drop any quick-filter text.
            if (List.Filter is ListFilter.Users or ListFilter.Computers) List.Filter = ListFilter.All;
            List.QuickFilter = string.Empty;
            await List.LoadContainerAsync(actualParent);
        }
        var created = List.Rows.FirstOrDefault(r => string.Equals(r.DistinguishedName, newDn, StringComparison.OrdinalIgnoreCase));
        if (created is not null) List.SelectedRow = created;
        StatusMessage = created is not null
            ? $"Created group “{created.Name}”."
            : $"Created group, but it isn't shown in the current view: {newDn}";
    }

    /// <summary>Permanently deletes an OU (right-click ▸ Delete ▸ "Yes, I'm sure…"), gated by a protection check
    /// and a type-the-random-string confirmation. Deletes the whole subtree, so everything under the OU goes too.</summary>
    private bool _deleting; // guards the delete flow against a second launch during the async protection check

    public async Task DeleteOuAsync(TreeNodeViewModel? node)
    {
        if (node is null || !node.IsOrganizationalUnit || string.IsNullOrWhiteSpace(node.DistinguishedName)) return;
        if (_deleting) return;
        _deleting = true;
        try
        {
            var dn = node.DistinguishedName;

            // A protected OU can't be deleted until protection is removed — check first so the user isn't asked to
            // type the confirmation string only to hit an access-denied error at the end.
            bool isProtected;
            try { isProtected = await _directory.GetDeletionProtectionAsync(dn); }
            catch { isProtected = false; } // unreadable DACL: fall through and let the delete surface any real error
            if (isProtected)
            {
                _dialogs.Alert("Protected from deletion",
                    $"“{node.Name}” is protected from accidental deletion, so it can't be deleted.\n\n" +
                    "Open its Properties, clear “Protect object from accidental deletion”, then try the delete again.");
                return;
            }

            // Strong confirmation: the user must type a fresh random string exactly (case-sensitive).
            var phrase = RandomConfirmationString();
            var lines = new[]
            {
                $"OU: {node.Name}",
                dn,
                string.Empty,
                "This permanently deletes the OU AND EVERYTHING INSIDE IT — every child OU, user, group, and computer.",
                "This cannot be undone.",
            };
            if (!_dialogs.ConfirmWithPhrase("Delete OU", $"Permanently delete “{node.Name}” and all of its contents?", lines, phrase))
                return;

            var parent = FindNodeByDn(DirectoryService.ParentDn(dn));
            // Right-click doesn't change the selection, so the delete target is often not the selected node. If the
            // selection is anywhere inside the subtree being deleted, it must move to a live container afterward.
            var selectionInSubtree = SelectedNode is { } sel && IsSelfOrDescendantDn(sel.DistinguishedName, dn);

            try
            {
                await _directory.DeleteObjectAsync(dn);
                // By DN rather than parent?.Children.Remove(node): see RemoveNodeByDn. The old line did
                // nothing whenever the node was not held by the DN-matched parent.
                RemoveNodeByDn(dn);
                ReleaseEditPane(open => IsSelfOrDescendantDn(open, dn));
                if (selectionInSubtree && parent is not null)
                    SelectedNode = parent; // OnSelectedNodeChanged re-points the object list to the (live) parent
                else
                    await List.ReloadAsync();
                StatusMessage = $"Deleted OU “{node.Name}”.";
            }
            catch (Exception ex)
            {
                // DeleteTree isn't atomic — a protected descendant (or missing rights on part of the subtree) can
                // leave the OU PARTLY deleted. Refresh the OU's children from AD so the tree shows what remains,
                // move off any now-deleted selection, and warn that the delete may be incomplete.
                try { node.Invalidate(); await node.EnsureChildrenAsync(); } catch { /* best effort */ }
                ReleaseEditPane(open => IsSelfOrDescendantDn(open, dn));
                if (selectionInSubtree && !ReferenceEquals(SelectedNode, node)) SelectedNode = node;
                try { await List.ReloadAsync(); } catch { /* best effort */ }
                _dialogs.Alert("Delete may be incomplete",
                    $"Deleting “{node.Name}” didn't finish, so SOME of its contents may already be permanently deleted " +
                    "(a child object may be protected from accidental deletion, or you may lack rights on part of the subtree). " +
                    "The tree has been refreshed to show what remains.\n\n" + DirectoryService.Friendly(ex));
            }
        }
        finally { _deleting = false; }
    }

    /// <summary>True when <paramref name="candidate"/> is <paramref name="ancestorDn"/> itself or a descendant of
    /// it (DN-suffix test) — used to move a selection off a subtree that's being deleted.</summary>
    private static bool IsSelfOrDescendantDn(string candidate, string ancestorDn) =>
        !string.IsNullOrEmpty(candidate) &&
        (string.Equals(candidate, ancestorDn, StringComparison.OrdinalIgnoreCase)
         || candidate.EndsWith("," + ancestorDn, StringComparison.OrdinalIgnoreCase));

    /// <summary>A fresh confirmation token: 10–12 alphanumeric characters (confusable glyphs omitted), that the
    /// user must type exactly to authorize a destructive delete.</summary>
    private static string RandomConfirmationString()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var length = System.Security.Cryptography.RandomNumberGenerator.GetInt32(10, 13); // 10–12 inclusive
        return new string(System.Security.Cryptography.RandomNumberGenerator.GetItems<char>(alphabet, length));
    }

    /// <summary>Finds a tree node by distinguished name (case-insensitive) across all roots; null if not present.</summary>
    /// <summary>
    /// Drops the tree node for <paramref name="dn"/>, and its whole subtree, from wherever it is held.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Searches for the node's OWNING parent rather than resolving <c>ParentDn(dn)</c> and removing from
    /// that. The two are not the same thing: a pinned favourite is its own root, so the node an operator
    /// right-clicked can sit somewhere whose DN is not the parent DN. Removing from the DN-matched parent
    /// then silently does nothing, and the deleted OU stays in the tree — which is what was reported.
    /// </para>
    /// <para>
    /// Every match is removed, not the first: the same DN can legitimately appear more than once.
    /// </para>
    /// </remarks>
    private bool RemoveNodeByDn(string dn)
    {
        if (string.IsNullOrWhiteSpace(dn)) return false;
        var removed = false;
        foreach (var root in RootNodes) removed |= RemoveNodeByDn(root, dn);
        return removed;
    }

    private static bool RemoveNodeByDn(TreeNodeViewModel node, string dn)
    {
        var removed = false;
        // Backwards: removing shifts everything after it down.
        for (var i = node.Children.Count - 1; i >= 0; i--)
        {
            var child = node.Children[i];
            if (string.Equals(child.DistinguishedName, dn, StringComparison.OrdinalIgnoreCase))
            {
                node.Children.RemoveAt(i);
                removed = true;
                continue;
            }
            removed |= RemoveNodeByDn(child, dn);
        }
        return removed;
    }

    private TreeNodeViewModel? FindNodeByDn(string dn)
    {
        if (string.IsNullOrWhiteSpace(dn)) return null;
        foreach (var root in RootNodes)
            if (FindNodeByDn(root, dn) is { } found) return found;
        return null;
    }

    private static TreeNodeViewModel? FindNodeByDn(TreeNodeViewModel node, string dn)
    {
        if (string.Equals(node.DistinguishedName, dn, StringComparison.OrdinalIgnoreCase)) return node;
        foreach (var child in node.Children)
            if (FindNodeByDn(child, dn) is { } found) return found;
        return null;
    }

    // --- Scenarios ---

    [RelayCommand]
    private void ManageScenarios()
    {
        _dialogs.ShowScenarioEditor(ReloadScenarios);
        SweepGroupReferences();
    }

    /// <summary>Rebuilds the runnable-scenario menu items from the store (called at startup and after edits).</summary>
    public void ReloadScenarios()
    {
        ScenarioMenuItems.Clear();
        foreach (var s in _scenarios.LoadAll()) ScenarioMenuItems.Add(new ScenarioMenuItem(s, this));
        HasScenarios = ScenarioMenuItems.Count > 0;
    }

    /// <summary>Runs a scenario against the current selection (invoked by a scenario menu item).</summary>
    public async Task RunScenarioAsync(Scenario scenario)
    {
        if (_scenarioRunning) return;
        var rows = SelectedRowsOrSingle();
        if (rows.Count == 0) { _dialogs.Alert(scenario.Name, "Select one or more objects to run this scenario on."); return; }

        var lines = new List<string> { "Steps (run in order):" };
        lines.AddRange(scenario.Steps.Select((s, i) => $"   {i + 1}. {DescribeStep(s)}"));

        // Call out the consequences that aren't obvious from the step list — especially in a hybrid tenant.
        // A Save-operation-log step records the removed groups (with DNs/ids) so they can be re-added; without
        // it, nothing persists them. Word the remove-all-groups cautions accordingly.
        var wantsLog = scenario.Steps.Any(s => s.Action == ScenarioActionType.SaveOperationLog);
        var cautions = new List<string>();
        if (scenario.Steps.Any(s => s.Action == ScenarioActionType.RemoveAllGroups))
            cautions.Add(wantsLog
                ? "• Removes ALL on-prem group memberships — recorded in the operation log (with DNs) so they can be re-added, though membership is not auto-restored."
                : "• Removes ALL on-prem group memberships — NOT recorded (add a Save-operation-log step to keep a re-addable record).");
        if (scenario.Steps.Any(s => s.Action == ScenarioActionType.CloudRemoveAllGroups))
            cautions.Add(wantsLog
                ? "• Removes ALL cloud (Entra) group memberships — recorded in the operation log; dynamic and on-prem-synced groups are skipped."
                : "• Removes ALL cloud (Entra) group memberships — NOT recorded (add a Save-operation-log step); dynamic and on-prem-synced groups are skipped.");
        if (scenario.Steps.Any(s => s.Action == ScenarioActionType.MoveToOu && !string.IsNullOrWhiteSpace(s.TargetOu)))
            cautions.Add("• Moves the object. On a directory-synced (hybrid) object, the next Entra Connect sync may "
                       + "disable or SOFT-DELETE the cloud user and mailbox (recoverable for ~30 days).");
        if (scenario.Steps.Any(s => s.Action is ScenarioActionType.CloudDisableAccount or ScenarioActionType.CloudEnableAccount
                or ScenarioActionType.CloudRevokeSessions or ScenarioActionType.CloudAddToGroups or ScenarioActionType.CloudRemoveFromGroups
                or ScenarioActionType.CloudRemoveAllGroups))
            cautions.Add("• Includes Entra ID (cloud) steps — requires being signed in to Entra ID; they act on each "
                       + "object's synced cloud twin (skipped per-object if no cloud match is found).");
        if (scenario.Steps.Any(s => s.Action is ScenarioActionType.ExchangeConvertToShared or ScenarioActionType.ExchangeConvertToRegular
                or ScenarioActionType.ExchangeSetForwarding or ScenarioActionType.ExchangeClearForwarding
                or ScenarioActionType.ExchangeDelegateToManager))
            cautions.Add("• Includes Exchange Online (mailbox) steps — requires being signed in to Entra ID and an "
                       + "Exchange admin role; they act on each user's mailbox by UPN.");
        if (cautions.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("⚠ Caution:");
            lines.AddRange(cautions);
        }

        // Does this scenario ask for an operation log? If so, remind the operator where it will be saved.
        var defaultLogDir = OperationLog.ResolveDirectory(Settings);
        var defaultLogName = $"{OperationLog.SafeFileNamePart(scenario.Name)}-{DateTime.Now:yyyyMMdd-HHmmss}.log";
        if (wantsLog)
        {
            lines.Add(string.Empty);
            lines.Add("📝 An operation log of the steps taken and changes made will be saved to:");
            lines.Add($"   {Path.Combine(defaultLogDir, defaultLogName)}");
            lines.Add("   (You can change the location after confirming.)");
        }

        lines.Add(string.Empty);
        lines.Add($"Targets ({rows.Count}):");
        lines.AddRange(rows.Select(r => $"   {r.Type}: {r.Name}"));

        // A scenario can be destructive and hard to undo at scale, so running it on more than one object
        // requires typing the object count (the same safeguard as bulk delete); a single object is a plain confirm.
        var title = $"Run scenario: {scenario.Name}";
        var heading = $"Run “{scenario.Name}” on {rows.Count} object(s)?";
        // A scenario acts on the object open in the edit pane too, so its unsaved edits are dealt with first.
        if (!await ConfirmPaneBeforeAsync(rows)) return;

        var approved = rows.Count == 1
            ? _dialogs.Confirm(title, heading, lines)
            : _dialogs.ConfirmWithPhrase(title, heading + "  This may be hard to undo.", lines, rows.Count.ToString());
        if (!approved) return;

        // Let the operator override the log destination (default = the global folder + a timestamped name).
        string? logPath = null;
        if (wantsLog)
        {
            logPath = _dialogs.PromptSaveFile(
                "Log files (*.log)|*.log|Text files (*.txt)|*.txt|All files (*.*)|*.*",
                defaultLogName, defaultLogDir);
            if (logPath is null &&
                !_dialogs.Confirm(title, "No log location was chosen — run the scenario without saving a log?",
                    new[] { "The scenario will still run; just no log file will be written." }))
                return;
        }

        _scenarioRunning = true;
        try
        {
            StatusMessage = $"Running “{scenario.Name}”…";
            var operationLog = logPath is not null ? new List<string>() : null;
            // The progress window runs the scenario and streams each step live; it returns once the operator closes it.
            var result = _dialogs.ShowScenarioRun(scenario, rows, operationLog);
            ReleaseEditPane(dn => rows.Any(r => string.Equals(r.DistinguishedName, dn, StringComparison.OrdinalIgnoreCase)));
            await List.ReloadAsync();

            var savedTo = logPath is not null && operationLog is not null
                ? WriteOperationLog(logPath, scenario, rows, result, operationLog)
                : null;

            StatusMessage = $"Scenario “{scenario.Name}”: {result.SuccessCount} ok, {result.FailureCount} failed."
                          + (savedTo is not null ? $"  Log saved to {savedTo}." : string.Empty);
        }
        finally { _scenarioRunning = false; }
    }

    /// <summary>Writes the run's operation log (header + per-target steps/changes + summary) to <paramref name="path"/>.
    /// Returns the path on success; surfaces (but doesn't rethrow) a write failure so the run still reports its result.</summary>
    private string? WriteOperationLog(string path, Scenario scenario, IReadOnlyList<AdObjectRow> targets, BulkResult result, IReadOnlyList<string> body)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("Unified Directory Manager — Operation Log");
            sb.AppendLine(new string('=', 64));
            sb.AppendLine($"Scenario : {scenario.Name}");
            if (!string.IsNullOrWhiteSpace(scenario.Description)) sb.AppendLine($"Purpose  : {scenario.Description}");
            sb.AppendLine($"Run by   : {_directory.Current?.Username ?? "(unknown)"}");
            sb.AppendLine($"Run at   : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"Targets  : {targets.Count}");
            sb.AppendLine();
            foreach (var line in body) sb.AppendLine(line);
            sb.AppendLine(new string('-', 64));
            sb.AppendLine($"Summary  : {result.SuccessCount} succeeded, {result.FailureCount} failed.");

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, sb.ToString());
            AppLog.Instance.Info($"Saved scenario operation log to {path}.");
            return path;
        }
        catch (Exception ex)
        {
            AppLog.Instance.Error("Failed to write scenario operation log.", ex);
            _dialogs.Alert("Operation log",
                $"The scenario ran, but its log couldn't be saved to:\n{path}\n\n{ex.Message}");
            return null;
        }
    }

    private static string DescribeStep(ScenarioStep step) => step.Action switch
    {
        ScenarioActionType.Disable => "Disable account",
        ScenarioActionType.Enable => "Enable account",
        ScenarioActionType.Unlock => "Unlock account",
        ScenarioActionType.RemoveAllGroups => "Remove all group memberships",
        ScenarioActionType.AddToGroups => $"Add to {step.GroupDns.Count} group(s)",
        ScenarioActionType.RemoveFromGroups => $"Remove from {step.GroupDns.Count} group(s)",
        ScenarioActionType.SetAttribute => $"Set {step.Attribute} = {step.Value}",
        ScenarioActionType.ClearAttribute => $"Clear {step.Attribute}",
        ScenarioActionType.SetDescription => $"Set description = {step.Value}",
        ScenarioActionType.MoveToOu => $"Move to {step.TargetOu}",
        ScenarioActionType.CloudDisableAccount => "Cloud: disable account",
        ScenarioActionType.CloudEnableAccount => "Cloud: enable account",
        ScenarioActionType.CloudRevokeSessions => "Cloud: revoke sign-in sessions",
        ScenarioActionType.CloudAddToGroups => $"Cloud: add to {step.CloudGroups.Count} group(s)",
        ScenarioActionType.CloudRemoveFromGroups => $"Cloud: remove from {step.CloudGroups.Count} group(s)",
        ScenarioActionType.CloudRemoveAllGroups => "Cloud: remove from all groups",
        ScenarioActionType.ExchangeConvertToShared => "Exchange: convert mailbox to shared",
        ScenarioActionType.ExchangeConvertToRegular => "Exchange: convert mailbox to regular",
        ScenarioActionType.ExchangeSetForwarding => step.ForwardingTarget is null || string.IsNullOrWhiteSpace(step.ForwardingTarget.Identity)
            ? "Exchange: set mailbox forwarding (no target)"
            : $"Exchange: forward to {(string.IsNullOrWhiteSpace(step.ForwardingTarget.Name) ? step.ForwardingTarget.Identity : step.ForwardingTarget.Name)}"
              + (step.DeliverAndForward ? " (deliver + forward)" : " (forward only)"),
        ScenarioActionType.ExchangeClearForwarding => "Exchange: clear mailbox forwarding",
        ScenarioActionType.ExchangeDelegateToManager => "Exchange: delegate mailbox to manager (Full Access)",
        _ => step.Action.ToString(),
    };

    [RelayCommand(CanExecute = nameof(SelectionHasUsers))]
    private void SaveSelectedAsTemplate()
    {
        var user = SelectedRowsOrSingle().FirstOrDefault(r => r.Type == AdObjectType.User);
        if (user is null) { _dialogs.Alert("Save as template", "Select a user to copy into a new template."); return; }
        _dialogs.ShowCopyUserToTemplate(user.DistinguishedName);
        SweepGroupReferences();
    }

    [RelayCommand(CanExecute = nameof(SelectionHasUsers))]
    private void CopyUser()
    {
        var user = SelectedRowsOrSingle().FirstOrDefault(r => r.Type == AdObjectType.User);
        if (user is null) { _dialogs.Alert("Copy user", "Select a user to copy."); return; }
        _dialogs.ShowCopyUser(user.DistinguishedName, onCreated: () => _ = List.ReloadAsync());
    }

    [RelayCommand(CanExecute = nameof(SelectionHasUsers))]
    private void CopyGroupsToUser()
    {
        var user = SelectedRowsOrSingle().FirstOrDefault(r => r.Type == AdObjectType.User);
        if (user is null) { _dialogs.Alert("Copy groups to user", "Select the source user (whose groups to copy)."); return; }
        if (_dialogs.ShowCopyGroupsToUser(user.DistinguishedName)) _ = List.ReloadAsync();
    }

    /// <summary>
    /// Rebuilds <see cref="ToolbarItems"/> from the operator's saved layout (audit T1).
    /// </summary>
    /// <remarks>
    /// Two things are dropped silently rather than rendered: an item whose scope does not match the
    /// current view, and an item whose command does not resolve. The first is how the hand-written
    /// toolbar always behaved, with a Visibility binding per button. The second should be impossible —
    /// the suite walks the catalogue and fails by name if a command path goes stale — but a dead button
    /// is indistinguishable from a disabled one on screen, so it is left off rather than shown.
    /// </remarks>
    public void RebuildToolbar()
    {
        ToolbarItems.Clear();
        foreach (var id in ToolbarCatalogue.Normalise(Settings.ToolbarItemIds))
        {
            if (id == ToolbarCatalogue.SeparatorId)
            {
                // Never open with one, and never show two in a row once scope filtering has removed
                // what was between them: Normalise tidies the SAVED list, but which buttons survive
                // depends on the view, so it has to be done again here.
                if (ToolbarItems.Count > 0 && !ToolbarItems[^1].IsSeparator)
                    ToolbarItems.Add(ToolbarButtonViewModel.Separator());
                continue;
            }

            if (ToolbarCatalogue.Find(id) is not { } item) continue;
            if (!AppliesToCurrentView(item.Scope)) continue;
            if (ToolbarButtonViewModel.Resolve(this, item.CommandName) is not { } command) continue;
            ToolbarItems.Add(ToolbarButtonViewModel.For(item, command));
        }
        while (ToolbarItems.Count > 0 && ToolbarItems[^1].IsSeparator)
            ToolbarItems.RemoveAt(ToolbarItems.Count - 1);
    }

    private bool AppliesToCurrentView(ToolbarScope scope) => scope switch
    {
        ToolbarScope.OnPremOnly => IsAdView,
        ToolbarScope.CloudOnly => IsCloudView,
        _ => true,
    };

    private void UpdateSelectionState()
    {
        var rows = List.SelectedRows;
        HasSelection = rows.Count > 0;
        SelectionHasDisabled = rows.Any(r => r.Type is AdObjectType.User or AdObjectType.Computer && r.IsDisabled);
        SelectionHasEnabled = rows.Any(r => r.Type is AdObjectType.User or AdObjectType.Computer && !r.IsDisabled);
        SelectionHasUsers = rows.Any(r => r.Type == AdObjectType.User);
        SelectionIsOneUser = SelectedRowsOrSingle() is { Count: 1 } one && one[0].Type == AdObjectType.User;
        SelectionCanRename = SelectedRowsOrSingle() is { Count: 1 } single && single[0].Type is AdObjectType.Group or AdObjectType.User;
        SelectionHasGroups = rows.Any(r => r.Type == AdObjectType.Group);

        // The menu-bar entries for these actions disable with the selection; the context menu hides them.
        EnableSelectedCommand.NotifyCanExecuteChanged();
        DisableSelectedCommand.NotifyCanExecuteChanged();
        UnlockSelectedCommand.NotifyCanExecuteChanged();
        MoveSelectedToOuCommand.NotifyCanExecuteChanged();
        RenameSelectedCommand.NotifyCanExecuteChanged();
        SaveSelectedAsTemplateCommand.NotifyCanExecuteChanged();
        CopyUserCommand.NotifyCanExecuteChanged();
        CopyGroupsToUserCommand.NotifyCanExecuteChanged();
        ExportGroupMembersCommand.NotifyCanExecuteChanged();
        AppendGroupMembersCommand.NotifyCanExecuteChanged();
        ResetPasswordSelectedCommand.NotifyCanExecuteChanged();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
    }

    private List<AdObjectRow> SelectedRowsOrSingle() =>
        List.SelectedRows.Count > 0
            ? List.SelectedRows.ToList()
            : (List.SelectedRow is { } single ? new List<AdObjectRow> { single } : new List<AdObjectRow>());

    private void ReportBulk(BulkResult result, string pastVerb)
    {
        if (result.FailureCount > 0) _dialogs.ShowBulkResult(result);
        else StatusMessage = $"{pastVerb} {result.SuccessCount} object(s).";
    }

    [RelayCommand]
    private void ToggleDock() => EditDock = EditDock == EditPaneDock.Right ? EditPaneDock.Bottom : EditPaneDock.Right;

    [RelayCommand]
    private void OpenLogs()
    {
        try
        {
            var dir = AppLog.LogDirectory;
            if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
            else
                _dialogs.Alert("Logs", "No log directory is available.");
        }
        catch (Exception ex)
        {
            _dialogs.Alert("Logs", "Could not open the logs folder: " + ex.Message);
        }
    }

    [RelayCommand]
    private void ExportCsv()
    {
        if (List.Rows.Count == 0)
        {
            _dialogs.Alert("Export", "There is nothing in the list to export.");
            return;
        }
        var path = _dialogs.PromptSaveFile("CSV files (*.csv)|*.csv|All files (*.*)|*.*", "ad-export.csv");
        if (path is null) return;
        try
        {
            System.IO.File.WriteAllText(path, List.BuildCsv(), new System.Text.UTF8Encoding(true));
            AppLog.Instance.Info($"Exported {List.Rows.Count} row(s) to {path}.");
            _dialogs.Alert("Export", $"Exported {List.Rows.Count} object(s) to:\n{path}");
        }
        catch (Exception ex)
        {
            _dialogs.Alert("Export failed", ex.Message);
        }
    }

    /// <summary>Writes the selected groups' members to a new CSV, replacing anything already at that path.</summary>
    [RelayCommand(CanExecute = nameof(SelectionHasGroups))]
    private Task ExportGroupMembersAsync() => ExportGroupMembersAsync(append: false);

    /// <summary>
    /// Adds the selected groups' members to the end of an existing export.
    ///
    /// A separate command rather than a prompt on the save path, because the save dialog's own "replace
    /// this file?" already means replace — answering it and then being asked a second, opposite question
    /// is how somebody overwrites a file they meant to add to.
    /// </summary>
    [RelayCommand(CanExecute = nameof(SelectionHasGroups))]
    private Task AppendGroupMembersAsync() => ExportGroupMembersAsync(append: true);

    private async Task ExportGroupMembersAsync(bool append)
    {
        var groups = SelectedRowsOrSingle().Where(r => r.Type == AdObjectType.Group).ToList();
        if (groups.Count == 0)
        {
            _dialogs.Alert("Export group members", "Select one or more groups first.");
            return;
        }

        string? path;
        GroupMemberCsv.AppendPlan plan;
        if (append)
        {
            path = _dialogs.PromptOpenFile("CSV files (*.csv)|*.csv|All files (*.*)|*.*");
            if (path is null) return;
            plan = GroupMemberCsv.PlanAppend(path);
            if (!plan.CanWrite)
            {
                // Refused rather than written: a file with different columns would stop parsing as either
                // thing, and nobody would find out until they opened it.
                _dialogs.Alert("Can't append to that file", plan.Problem ?? "That file cannot be appended to.");
                return;
            }
        }
        else
        {
            var suggested = groups.Count == 1
                ? $"{OperationLog.SafeFileNamePart(groups[0].Name)}-members.csv"
                : "group-members.csv";
            path = _dialogs.PromptSaveFile("CSV files (*.csv)|*.csv|All files (*.*)|*.*", suggested);
            if (path is null) return;
            plan = GroupMemberCsv.FreshFile;
        }

        var rows = new List<string>();
        var incomplete = new List<string>();
        var unreadable = new List<string>();
        var members = 0;

        try
        {
            for (var i = 0; i < groups.Count; i++)
            {
                var group = groups[i];
                StatusMessage = $"Reading members… ({i + 1}/{groups.Count}) {group.Name}";
                var result = await _directory.GetGroupMembersAsync(group.DistinguishedName);

                rows.AddRange(GroupMemberCsv.Rows(group.Name, group.DistinguishedName, result));
                members += result.Members.Count;
                if (result.Truncated) incomplete.Add(group.Name);
                else if (result.Members.Count == 0 && result.Unconfirmed) unreadable.Add(group.Name);
            }

            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);

            var text = GroupMemberCsv.Compose(plan, rows);
            if (append)
                // No encoding argument: appending one would write a second byte-order mark into the middle
                // of the file. The header this is being added under already carries the file's encoding.
                System.IO.File.AppendAllText(path, text);
            else
                System.IO.File.WriteAllText(path, text, new System.Text.UTF8Encoding(true));

            AppLog.Instance.Info(
                $"{(append ? "Appended" : "Exported")} {members} member(s) from {groups.Count} group(s) to {path}.");

            // The warnings go in the message as well as in the file's Status column: an operator who is
            // about to act on this needs to see them now, not when somebody opens the sheet next week.
            var summary = new StringBuilder();
            summary.Append($"{(append ? "Added" : "Exported")} {members} member(s) from {groups.Count} group(s):")
                   .Append(Environment.NewLine).Append(path);
            if (incomplete.Count > 0)
                summary.Append(Environment.NewLine).Append(Environment.NewLine)
                       .Append($"⚠ INCOMPLETE — the member list was cut short for: {string.Join(", ", incomplete)}. ")
                       .Append("Those groups have more members than the file shows.");
            if (unreadable.Count > 0)
                summary.Append(Environment.NewLine).Append(Environment.NewLine)
                       .Append($"⚠ UNREADABLE — membership could not be read for: {string.Join(", ", unreadable)}. ")
                       .Append("These are NOT confirmed to be empty.");

            StatusMessage = incomplete.Count + unreadable.Count > 0
                ? $"Exported {members} member(s) — with warnings, see the message."
                : $"Exported {members} member(s) from {groups.Count} group(s).";
            _dialogs.Alert("Group members", summary.ToString());
        }
        catch (Exception ex)
        {
            StatusMessage = "Export failed.";
            _dialogs.Alert("Export failed", DirectoryService.Friendly(ex));
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task DeleteSelectedAsync()
    {
        var rows = List.SelectedRows.Count > 0
            ? List.SelectedRows.ToList()
            : (List.SelectedRow is { } single ? new List<AdObjectRow> { single } : new List<AdObjectRow>());
        if (rows.Count == 0)
        {
            _dialogs.Alert("Delete", "Select one or more objects in the list first.");
            return;
        }

        // Protected objects can't be deleted until protection is cleared. IsProtected is already populated on
        // every list row, so this costs nothing — skip them and offer to continue with the rest rather than
        // failing the whole batch on an access-denied.
        var blocked = rows.Where(r => r.IsProtected).ToList();
        if (blocked.Count > 0)
        {
            rows = rows.Where(r => !r.IsProtected).ToList();
            var blockedList = string.Join("\n", blocked.Select(r => $"   • {r.Name}"));
            if (rows.Count == 0)
            {
                _dialogs.Alert("Delete",
                    $"{(blocked.Count == 1 ? "That object is" : "Those objects are")} protected from accidental deletion:\n\n{blockedList}\n\n" +
                    "Clear “Protect object from accidental deletion” on the object first.");
                return;
            }
            if (!_dialogs.Confirm("Protected objects skipped",
                    $"{blocked.Count} of the selected object(s) are protected from accidental deletion and will be SKIPPED. Continue with the other {rows.Count}?",
                    blocked.Select(r => $"Skipped (protected): {r.Name}")))
                return;
        }

        // For groups, gather the full membership up front: the count makes the confirmation meaningful and the
        // same lists are reused for the records, so nothing is read twice.
        var groups = rows.Where(r => r.Type == AdObjectType.Group).ToList();
        var groupMembers = new Dictionary<string, GroupMembersResult>(StringComparer.OrdinalIgnoreCase);
        if (groups.Count > 0)
        {
            StatusMessage = "Reading group membership…";
            foreach (var g in groups)
            {
                try { groupMembers[g.DistinguishedName] = await _directory.GetGroupMembersAsync(g.DistinguishedName); }
                catch (Exception ex) { AppLog.Instance.Warn($"Could not read members of {g.Name}: {DirectoryService.Friendly(ex)}"); }
            }
            StatusMessage = "Ready.";
        }
        _pendingDeleteMembership = groupMembers;

        var lines = new[] { "This is PERMANENT and cannot be undone:" }
            .Concat(rows.Select(r => $"• {r.Type}: {r.Name}  ({r.DistinguishedName})" + MembershipNote(r)))
            .ToList();

        // Bulk delete keeps the existing safeguard: type the count. A selection containing a group also offers to
        // save a record (attributes + members) of each group before it goes.
        var phrase = rows.Count == 1 ? null : rows.Count.ToString();
        var heading = rows.Count == 1 ? "Delete this object?" : $"Delete {rows.Count} objects? This is permanent.";
        bool saveRecords;
        if (groups.Count > 0)
        {
            var answer = _dialogs.ConfirmDelete("Delete", heading, lines, phrase, offerRecord: true, recordDefault: true);
            if (answer is null) return;
            saveRecords = answer.Value;
        }
        else
        {
            var approved = phrase is null
                ? _dialogs.Confirm("Delete object", heading, lines)
                : _dialogs.ConfirmWithPhrase("Delete objects", heading, lines, phrase);
            if (!approved) return;
            saveRecords = false;
        }

        var recordDirectory = OperationLog.ResolveDirectory(Settings);
        var stamp = DateTime.Now;
        var ok = 0;
        var errors = new List<string>();
        var skipped = new List<string>();
        string? lastRecordPath = null;

        foreach (var row in rows)
        {
            // Write the record BEFORE deleting. If it can't be written we skip the delete: a record was asked for,
            // and failing to produce one is not a reason to lose the group anyway.
            if (saveRecords && row.Type == AdObjectType.Group)
            {
                try
                {
                    // A membership read that failed, or one we KNOW is truncated, must not become a record that
                    // looks authoritative — that would silently lose exactly what the record exists to preserve.
                    if (!groupMembers.TryGetValue(row.DistinguishedName, out var membership))
                        throw new InvalidOperationException("its membership could not be read, so the record would be incomplete");
                    if (membership.Truncated)
                        throw new InvalidOperationException("only part of its membership could be read, so the record would be incomplete");

                    var info = await _directory.GetBasicInfoAsync(row.DistinguishedName);
                    var attrs = await _directory.LoadObjectAsync(row.DistinguishedName);
                    var typeLabel = GroupTypeClassifier.Describe(
                        attrs.FirstOrDefault(a => a.LdapName.Equals("groupType", StringComparison.OrdinalIgnoreCase))?.RawValues.FirstOrDefault());
                    // An unconfirmed (possibly unreadable) membership is still recorded, but stamped so nobody
                    // later reads "0 members" as fact.
                    var caveat = membership.Unconfirmed
                        ? "No members were returned, and the group could NOT be confirmed empty — its membership was "
                          + "not readable with the permissions used. Do NOT treat this record as proof the group was empty."
                        : null;
                    (lastRecordPath, _) = GroupDeletionRecord.Write(recordDirectory, info, typeLabel, attrs, membership.Members, stamp, caveat);
                }
                catch (Exception ex)
                {
                    skipped.Add($"{row.Name}: record could not be saved, so it was NOT deleted — {DirectoryService.Friendly(ex)}");
                    continue;
                }
            }

            try
            {
                await _directory.DeleteObjectAsync(row.DistinguishedName);
                ok++;
                // An OU or container can reach this path from advanced-search results, and this used to
                // reload the list and stop. The tree kept the node, and clicking it asked the DC for a DN
                // that no longer existed — which is how a delete produced "NO_OBJECT" seconds later.
                if (row.Type.IsContainerLike()) RemoveNodeByDn(row.DistinguishedName);
            }
            catch (Exception ex) { errors.Add($"{row.Name}: {DirectoryService.Friendly(ex)}"); }
        }

        ReleaseEditPane(dn => rows.Any(r => string.Equals(r.DistinguishedName, dn, StringComparison.OrdinalIgnoreCase)));
        await List.ReloadAsync();

        // Always say where the records went — including on the failure path, where a record may have been written
        // for a group whose delete then failed (the file exists and the group doesn't match it).
        var recordNote = lastRecordPath is not null
            ? $"\n\nRecord(s) were saved to:\n{System.IO.Path.GetDirectoryName(lastRecordPath)}"
            : string.Empty;
        var problems = errors.Concat(skipped).ToList();
        if (problems.Count > 0)
            _dialogs.Alert("Delete",
                $"Deleted {ok}; {problems.Count} not deleted:\n" + string.Join("\n", problems)
                + (errors.Count > 0 && lastRecordPath is not null
                    ? "\n\nNote: a record may have been written for a group whose deletion then failed — that group still exists."
                    : string.Empty)
                + recordNote);
        else
            StatusMessage = $"Deleted {ok} object(s)."
                          + (lastRecordPath is not null ? $"  Record(s) saved to {System.IO.Path.GetDirectoryName(lastRecordPath)}." : string.Empty);
    }

    [RelayCommand]
    private void OpenSelected()
    {
        var row = List.SelectedRow;
        if (row is null) { _dialogs.Alert("Open", "Select an object in the list first."); return; }
        _dialogs.OpenObjectEditor(row.DistinguishedName, row.Type, row.Name, () => _ = List.ReloadAsync());
    }

    [RelayCommand]
    private void ViewLog() => _dialogs.ShowLogViewer();

    [RelayCommand]
    private void About() => _dialogs.ShowAbout();

    [RelayCommand]
    private void ViewReadme() => _dialogs.ShowReadme();

    [RelayCommand]
    private void EntraSync() => _dialogs.ShowEntraSync();

    [RelayCommand]
    private void Exit() => System.Windows.Application.Current.Shutdown();

    private void SetError(string message)
    {
        StatusMessage = message;
        AppLog.Instance.Warn(message);
    }
}

/// <summary>A saved scenario surfaced in menus: its name plus a command that runs it on the selection.</summary>
public sealed class ScenarioMenuItem
{
    public string Name { get; }
    public IRelayCommand RunCommand { get; }

    public ScenarioMenuItem(Scenario scenario, MainViewModel owner)
    {
        Name = scenario.Name;
        RunCommand = new RelayCommand(() => _ = owner.RunScenarioAsync(scenario));
    }
}
