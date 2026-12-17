using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnifiedDirectoryManager.Models;
using UnifiedDirectoryManager.Services;

namespace UnifiedDirectoryManager.ViewModels;

/// <summary>A naming convention the rename dialog can derive the new names from: a template's patterns, or none.</summary>
public sealed record RenameNamingChoice(string Label, UserTemplate? Template)
{
    public const string NoneLabel = "(None: built-in patterns, keep the user's domains)";
    public override string ToString() => Label;
}

/// <summary>
/// The Rename User dialog. Names always; the logon names when "Change the logon name" is ticked, and the email address
/// when "Change the email address" is, each without the other if wanted. Derived fields follow the first and last name until the operator edits one, using the
/// chosen naming template's patterns, and every check and write is left to <see cref="UserRenameService"/>.
/// </summary>
public partial class RenameUserViewModel : ObservableObject
{
    private readonly UserRenameService _service;
    private readonly IDialogService _dialogs;
    private readonly UserRenameSource _source;
    private readonly Func<CancellationToken, Task<string>>? _syncNow;

    /// <summary>Set while fields are filled from the user, so filling them is not mistaken for typing.</summary>
    private bool _filling;

    // Each derived field follows the names only while it still holds what was last derived for it.
    private string? _nameSuggestion;
    private string? _displaySuggestion;
    private string? _samSuggestion;
    private string? _upnSuggestion;
    private string? _addressSuggestion;

    public RenameUserViewModel(UserRenameService service, IDialogService dialogs, UserRenameSource source,
        IEnumerable<UserTemplate> templates, string? defaultTemplateName, Func<CancellationToken, Task<string>>? syncNow)
    {
        _service = service;
        _dialogs = dialogs;
        _source = source;
        _syncNow = syncNow;
        _defaultTemplateName = defaultTemplateName;
        _title = string.IsNullOrWhiteSpace(source.DisplayHint) ? "Rename user" : $"Rename “{source.DisplayHint}”";
        NamingChoices.Add(new RenameNamingChoice(RenameNamingChoice.NoneLabel, null));
        foreach (var t in templates) NamingChoices.Add(new RenameNamingChoice(t.Name, t));
    }

    private readonly string? _defaultTemplateName;

    [ObservableProperty] private string _title;
    [ObservableProperty] private bool _isLoading = true;
    [ObservableProperty] private bool _loadFailed;
    [ObservableProperty] private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRenameButton), nameof(CloseLabel), nameof(ShowNotes), nameof(IsEditable))]
    private bool _isDone;

    public bool ShowRenameButton => !IsDone;
    /// <summary>Cancel before anything is written; Close after, because by then there is nothing to cancel.</summary>
    public string CloseLabel => IsDone ? "Close" : "Cancel";
    public bool ShowNotes => !IsDone;
    public bool IsEditable => !IsDone;
    public bool HasResult => ResultLines.Count > 0;
    [ObservableProperty] private string _status = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowForm), nameof(HasAddress), nameof(ShowAddress), nameof(CurrentLogon), nameof(CurrentAddress))]
    private UserRenameSubject? _subject;

    public ObservableCollection<RenameNamingChoice> NamingChoices { get; } = new();
    [ObservableProperty] private RenameNamingChoice? _selectedNamingChoice;

    [ObservableProperty] private string _firstName = string.Empty;
    [ObservableProperty] private string _lastName = string.Empty;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _displayName = string.Empty;

    /// <summary>Change the pre-Windows 2000 logon name and the UPN.</summary>
    [ObservableProperty] private bool _changeLogon;

    /// <summary>
    /// Change the primary email address. Independent of <see cref="ChangeLogon"/>: a user who keeps their sign-in
    /// name can still take a new address (a name change, say). Ticking the logon name ticks this too, because
    /// Microsoft recommends the two change together; it can be unticked.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAddress))]
    private bool _changeAddress;

    [ObservableProperty] private string _samAccountName = string.Empty;
    [ObservableProperty] private string _upn = string.Empty;
    [ObservableProperty] private string _newAddress = string.Empty;

    /// <summary>Keep every replaced address as an alias. On by default: removing one bounces the mail sent to it.</summary>
    [ObservableProperty] private bool _keepOldAddress = true;

    [ObservableProperty] private bool _showSyncNow;

    public bool ShowForm => Subject is not null;
    public bool HasAddress => Subject?.HasAddress == true;
    public bool ShowAddress => ChangeAddress && HasAddress;
    public string CurrentLogon => Subject is null ? string.Empty : $"{Subject.SamAccountName}  ·  {Subject.Upn}";
    public string CurrentAddress => Subject?.PrimaryAddress ?? string.Empty;

    /// <summary>What the operator should know before renaming this user.</summary>
    public ObservableCollection<string> Notes { get; } = new();

    /// <summary>What the rename did, read back from AD, once it has run.</summary>
    public ObservableCollection<string> ResultLines { get; } = new();

    /// <summary>The last rename's outcome; null until something was written. The caller refreshes from it.</summary>
    public UserRenameOutcome? Outcome { get; private set; }

    /// <summary>Reads the user and fills the form. The window calls this once it is shown.</summary>
    public async Task LoadAsync()
    {
        IsLoading = true;
        try { Fill(await _service.LoadAsync(_source)); }
        catch (Exception ex)
        {
            LoadFailed = true;
            Status = ex is InvalidOperationException ? ex.Message : "The user could not be read: " + UserRenameService.Friendly(ex);
        }
        finally { IsLoading = false; }
    }

    private void Fill(UserRenameSubject s)
    {
        _filling = true;
        try
        {
            Subject = s;
            FirstName = s.FirstName;
            LastName = s.LastName;
            Name = s.Name;
            DisplayName = s.DisplayName;
            ChangeLogon = false;
            ChangeAddress = false;
            SamAccountName = s.SamAccountName;
            Upn = s.Upn;
            NewAddress = s.PrimaryAddress ?? string.Empty;
            KeepOldAddress = true;
            SelectedNamingChoice = DetectConvention(s);

            // The full and display names follow the first and last name only if they followed them before.
            var now = Derive();
            _nameSuggestion = string.Equals(s.Name, now.Name, StringComparison.Ordinal) ? s.Name : null;
            _displaySuggestion = string.Equals(s.DisplayName, now.Display, StringComparison.Ordinal) ? s.DisplayName : null;
            _samSuggestion = _upnSuggestion = _addressSuggestion = null;
        }
        finally { _filling = false; }

        Notes.Clear();
        if (s.RedirectedFromCloud)
            Notes.Add("This user is synchronized from Active Directory, so it is renamed there. Microsoft 365 shows the new names after the next Entra Connect sync.");
        Notes.Add("Changing only the names has no effect on the user: they sign in, and receive mail, as before.");
    }

    /// <summary>
    /// The naming template the user appears to have been made with: the first whose logon-name pattern gives the
    /// user's logon name from their first and last name. Otherwise the operator's default, otherwise none.
    /// </summary>
    private RenameNamingChoice DetectConvention(UserRenameSubject s)
    {
        foreach (var c in NamingChoices.Where(c => c.Template is not null))
            if (string.Equals(UserAttributeBuilder.ComputeSam(Input(c.Template, s.FirstName, s.LastName, s)), s.SamAccountName, StringComparison.OrdinalIgnoreCase))
                return c;
        return NamingChoices.FirstOrDefault(c => c.Template is not null
                   && string.Equals(c.Template.Name, _defaultTemplateName, StringComparison.OrdinalIgnoreCase))
               ?? NamingChoices[0];
    }

    private static UserAttributeBuilder.Input Input(UserTemplate? t, string first, string last, UserRenameSubject s) => new()
    {
        Template = t,
        FirstName = first,
        LastName = last,
        MiddleName = s.MiddleName,
        Initials = s.Initials,
        // The template's suffix, or the domain the user signs in with now.
        UpnSuffix = !string.IsNullOrWhiteSpace(t?.UpnSuffix) ? t!.UpnSuffix : GroupNaming.Domain(s.Upn),
    };

    /// <summary>What the chosen convention makes of the names typed now.</summary>
    private (string Name, string Display, string Sam, string Upn, string? Address) Derive()
    {
        var s = Subject!;
        var t = SelectedNamingChoice?.Template;
        // A pre-Windows 2000 name typed by hand is what {sam} means from then on, as New User's override is, so the
        // UPN and address made from it follow what was typed.
        var typedSam = ChangeLogon && _samSuggestion is not null && !string.Equals(SamAccountName, _samSuggestion, StringComparison.Ordinal)
            ? SamAccountName : string.Empty;
        var input = Input(t, FirstName, LastName, s) with { SamOverride = typedSam };
        var sam = UserAttributeBuilder.ComputeSam(input);
        var suggested = UserAttributeBuilder.Suggest(input);
        string Pattern(string ldap, string fallback) =>
            t is not null && t.AttributeDefaults.TryGetValue(ldap, out var v) && !string.IsNullOrWhiteSpace(v) ? v : fallback;
        var display = UserAttributeBuilder.Resolve(input.Tokens, Pattern("displayName", "{first} {last}"), sam).Trim();
        var name = t is not null && t.AttributeDefaults.TryGetValue("cn", out var cnPattern) && !string.IsNullOrWhiteSpace(cnPattern)
            ? UserAttributeBuilder.Resolve(input.Tokens, cnPattern, sam).Trim()
            : display;
        // A template's address pattern when it has one; otherwise the user's own address carried over to the new name.
        var address = !string.IsNullOrWhiteSpace(suggested.Email)
            ? suggested.Email
            : UserNaming.SuggestAddress(s.PrimaryAddress, s.SamAccountName, sam, s.Upn, suggested.Upn);
        return (name, display, sam, suggested.Upn, address);
    }

    partial void OnFirstNameChanged(string value) => Follow();
    partial void OnLastNameChanged(string value) => Follow();
    partial void OnSelectedNamingChoiceChanged(RenameNamingChoice? value) => Follow();
    partial void OnSamAccountNameChanged(string value) => Follow();

    /// <summary>Moves each derived field that still holds its last suggestion on to the new one.</summary>
    /// <param name="forceLogon">Put the suggested logon names in even over what is there (the box was just ticked).</param>
    /// <param name="forceAddress">The same for the address.</param>
    private void Follow(bool forceLogon = false, bool forceAddress = false)
    {
        if (_filling || Subject is null) return;
        var d = Derive();
        if (_nameSuggestion is not null && string.Equals(Name, _nameSuggestion, StringComparison.Ordinal))
        { _nameSuggestion = d.Name; Name = d.Name; }
        if (_displaySuggestion is not null && string.Equals(DisplayName, _displaySuggestion, StringComparison.Ordinal))
        { _displaySuggestion = d.Display; DisplayName = d.Display; }
        if (ChangeLogon)
        {
            if (forceLogon || (_samSuggestion is not null && string.Equals(SamAccountName, _samSuggestion, StringComparison.Ordinal)))
            { _samSuggestion = d.Sam; SamAccountName = d.Sam; }
            if (forceLogon || (_upnSuggestion is not null && string.Equals(Upn, _upnSuggestion, StringComparison.Ordinal)))
            { _upnSuggestion = d.Upn; Upn = d.Upn; }
        }
        if (ChangeAddress && HasAddress && d.Address is not null
            && (forceAddress || (_addressSuggestion is not null && string.Equals(NewAddress, _addressSuggestion, StringComparison.Ordinal))))
        { _addressSuggestion = d.Address; NewAddress = d.Address; }
    }

    partial void OnChangeLogonChanged(bool value)
    {
        if (_filling || Subject is null) return;
        if (value)
        {
            Follow(forceLogon: true);
            // Microsoft recommends the address change with the sign-in name; it stays separate, so it can be unticked.
            if (HasAddress) ChangeAddress = true;
            return;
        }
        // Unticked: the logon names go back to what the user has. The address is its own box.
        SamAccountName = Subject.SamAccountName;
        Upn = Subject.Upn;
        _samSuggestion = _upnSuggestion = null;
        Follow(); // an address still following the names follows the restored logon name
    }

    partial void OnChangeAddressChanged(bool value)
    {
        if (_filling || Subject is null) return;
        if (value) { Follow(forceAddress: true); return; }
        // Unticked: the address goes back to what the user has.
        NewAddress = Subject.PrimaryAddress ?? string.Empty;
        _addressSuggestion = null;
    }

    /// <summary>The request the form describes.</summary>
    public UserRenameRequest BuildRequest() => new(
        FirstName, LastName, Name, DisplayName, ChangeLogon,
        ChangeLogon ? SamAccountName : null,
        ChangeLogon ? Upn : null,
        ChangeAddress && HasAddress ? NewAddress : null,
        KeepOldAddress);

    private bool CanRename() => Subject is not null && !IsBusy && !IsDone;

    partial void OnIsBusyChanged(bool value) => RenameCommand.NotifyCanExecuteChanged();
    partial void OnIsDoneChanged(bool value) => RenameCommand.NotifyCanExecuteChanged();
    partial void OnSubjectChanged(UserRenameSubject? value) => RenameCommand.NotifyCanExecuteChanged();

    [RelayCommand(CanExecute = nameof(CanRename))]
    private async Task RenameAsync()
    {
        if (Subject is not { } subject || IsBusy) return;
        var request = BuildRequest();
        IsBusy = true;
        Status = "Checking…";
        try
        {
            var check = await _service.CheckAsync(subject, request);
            if (check.Problems.Count > 0) { Status = string.Join(Environment.NewLine, check.Problems); return; }
            if (check.Changes.Count == 0) { Status = "Nothing has changed."; return; }

            var lines = check.Changes.Select(c => $"{c.What}: {Shown(c.Before)}  →  {c.After}").ToList();
            if (check.Warnings.Count > 0)
            {
                lines.Add(string.Empty);
                lines.AddRange(check.Warnings.Select(w => "• " + w));
            }
            if (!_dialogs.Confirm("Rename user", $"Rename “{subject.Name}”?", lines))
            {
                Status = string.Empty;
                return;
            }

            Status = "Renaming…";
            var outcome = await _service.ApplyAsync(subject, request);
            // Kept even when it failed: the caller still refreshes, because part of it may have been written.
            Outcome = outcome;
            ShowResult(outcome);
            if (outcome.Succeeded)
            {
                IsDone = true;
                Status = "Renamed.";
                ShowSyncNow = _syncNow is not null;
            }
            else
            {
                Status = outcome.Error ?? "The rename did not finish.";
                // Some of it was written. Read the user again so a second try asks only for what is left.
                if (outcome.NamePending)
                {
                    // The names typed are kept. The logon names and address were written in the same modify as the
                    // rest, so after the read they are already the user's and there is nothing left to ask.
                    var keep = (FirstName, LastName, Name, DisplayName);
                    try
                    {
                        Fill(await _service.LoadAsync(new UserRenameSource(UserRenameOrigin.OnPremDn, outcome.Dn)));
                        _filling = true;
                        (FirstName, LastName, Name, DisplayName) = (keep.FirstName, keep.LastName, keep.Name, keep.DisplayName);
                        _filling = false;
                    }
                    catch (Exception ex) { Status += Environment.NewLine + "It could not be read again: " + UserRenameService.Friendly(ex); }
                }
            }
        }
        catch (Exception ex) { Status = "The rename failed: " + UserRenameService.Friendly(ex); }
        finally { IsBusy = false; }

        static string Shown(string s) => string.IsNullOrWhiteSpace(s) ? "(none)" : s;
    }

    private void ShowResult(UserRenameOutcome outcome)
    {
        ResultLines.Clear();
        ResultLines.Add($"Full name: {outcome.ActualName}");
        ResultLines.Add($"Display name: {(string.IsNullOrWhiteSpace(outcome.ActualDisplayName) ? "(none)" : outcome.ActualDisplayName)}");
        ResultLines.Add($"Logon names: {outcome.ActualSamAccountName}  ·  {outcome.ActualUpn}");
        if (!string.IsNullOrWhiteSpace(outcome.ActualPrimaryAddress)) ResultLines.Add($"Email address: {outcome.ActualPrimaryAddress}");
        foreach (var note in outcome.Notes) ResultLines.Add("• " + note);
        OnPropertyChanged(nameof(HasResult));
    }

    private bool CanSyncNow() => ShowSyncNow && !IsBusy;

    partial void OnShowSyncNowChanged(bool value) => SyncNowCommand.NotifyCanExecuteChanged();

    /// <summary>Starts an Entra Connect delta sync, so the new names reach the cloud without waiting.</summary>
    [RelayCommand(CanExecute = nameof(CanSyncNow))]
    private async Task SyncNowAsync()
    {
        if (_syncNow is null) return;
        IsBusy = true;
        SyncNowCommand.NotifyCanExecuteChanged();
        Status = "Starting a delta sync…";
        try { Status = await _syncNow(CancellationToken.None); }
        catch (Exception ex) { Status = "The sync could not be started: " + ex.Message; }
        finally
        {
            IsBusy = false;
            SyncNowCommand.NotifyCanExecuteChanged();
        }
    }
}
