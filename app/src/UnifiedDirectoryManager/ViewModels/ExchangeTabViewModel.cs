using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnifiedDirectoryManager.Models;
using UnifiedDirectoryManager.Services;

namespace UnifiedDirectoryManager.ViewModels;

/// <summary>
/// Backs the edit-pane "ExOL" (Exchange Online) tab: reads the selected user's mailbox (type + forwarding)
/// and runs mailbox actions — convert to/from a shared mailbox and set/clear internal forwarding — resolved
/// by UPN via <see cref="IExchangeService"/>. Like the Cloud tab it never auto-fetches on selection (the admin
/// clicks "Look up mailbox") because connecting to Exchange Online is comparatively slow. Sign-in is inherited
/// from the Entra sign-in (the Exchange token is borrowed from it), so the tab reports the Graph sign-in state.
/// Every write confirms first and re-reads the mailbox afterward so the displayed state stays accurate.
/// </summary>
public partial class ExchangeTabViewModel : ObservableObject
{
    private readonly IExchangeService _exchange;
    private readonly IGraphService _graph;
    private readonly IDialogService _dialogs;

    private string? _identity; // the mailbox identity (UPN/primary SMTP) of the selected user

    /// <summary>
    /// The on-prem user's SID, until the first look-up has used it to find the cloud UPN. A renamed user's new UPN
    /// is unknown to Exchange until the next sync; the SID finds the mailbox in the meantime.
    /// </summary>
    private string? _onPremSid;

    [ObservableProperty] private string? _signedInAccount;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private bool _hasResult;

    // Read-only mailbox detail (populated on a successful look-up).
    [ObservableProperty] private string _displayName = string.Empty;
    [ObservableProperty] private string _primarySmtpAddress = string.Empty;
    [ObservableProperty] private string _mailboxTypeText = string.Empty; // named ...Text to avoid colliding with the MailboxType enum
    [ObservableProperty] private string _forwarding = "(none)";

    /// <summary>True only when the loaded mailbox is Regular or Shared (i.e. convertible). Room/equipment
    /// (Unknown) mailboxes are out of scope, so the convert actions are hidden for them.</summary>
    [ObservableProperty] private bool _canConvert;

    /// <summary>For Set forwarding: also deliver a copy to the mailbox (vs. forward only). Seeded from the
    /// mailbox's current state on load so re-pointing forwarding doesn't silently drop retention.</summary>
    [ObservableProperty] private bool _deliverAndForward;

    /// <summary>Current delegates on the mailbox (Full Access / Send As / Send on Behalf, merged per delegate).</summary>
    public ObservableCollection<MailboxDelegate> Delegates { get; } = new();

    /// <summary>Header for the delegates list — makes the count / empty state explicit (e.g. "Delegates (2)").</summary>
    [ObservableProperty] private string _delegatesHeader = "Delegates";

    // Which permissions "Add delegate…" grants, and (Full Access only) whether to auto-map into Outlook.
    [ObservableProperty] private bool _grantFullAccess = true;
    [ObservableProperty] private bool _grantSendAs;
    [ObservableProperty] private bool _grantSendOnBehalf;
    [ObservableProperty] private bool _grantAutoMapping = true;

    public ExchangeTabViewModel(IExchangeService exchange, IGraphService graph, IDialogService dialogs)
    {
        _exchange = exchange;
        _graph = graph;
        _dialogs = dialogs;
        RefreshStatus();
    }

    /// <summary>
    /// Points the tab at an AD object's mailbox identity, from the edit pane. Only a user has one — a group or
    /// a computer resolves to no target at all, which leaves the tab reporting that there is nothing to act on.
    /// </summary>
    public void SetTarget(AdObjectType type, string? identity, string? onPremSid = null)
    {
        SetTarget(type == AdObjectType.User ? identity : null);
        _onPremSid = type == AdObjectType.User ? onPremSid : null;
    }

    /// <summary>
    /// Points the tab at a mailbox identity directly. The cloud pane already knows it is looking at a mailbox,
    /// so it has no AD object type to offer and none to be gated on.
    /// </summary>
    public void SetTarget(string? identity)
    {
        _identity = string.IsNullOrWhiteSpace(identity) ? null : identity!.Trim();
        _onPremSid = null;
        HasResult = false;
        ClearDetail();
        RefreshStatus();
    }

    public void Reset() => SetTarget(null);

    private string TargetLabel => HasResult && !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName : _identity ?? "(unknown)";

    private void ClearDetail()
    {
        DisplayName = string.Empty;
        PrimarySmtpAddress = string.Empty;
        MailboxTypeText = string.Empty;
        Forwarding = "(none)";
        CanConvert = false;
        DeliverAndForward = false;
        Delegates.Clear();
        DelegatesHeader = "Delegates";
        GrantFullAccess = true;
        GrantSendAs = false;
        GrantSendOnBehalf = false;
        GrantAutoMapping = true;
    }

    private void RefreshStatus()
    {
        SignedInAccount = _graph.SignedInAccount;
        if (!_exchange.IsConfigured)
            StatusMessage = "Exchange Online isn't configured — set the tenant under File ▸ Settings ▸ Cloud.";
        else if (!_graph.IsSignedIn)
            StatusMessage = "Not signed in to Entra ID — sign in under File ▸ Settings ▸ Cloud.";
        else if (_identity is null)
            StatusMessage = "This user has no mailbox identity (userPrincipalName) to look up.";
        else if (!HasResult)
            StatusMessage = $"Signed in as {SignedInAccount}. Click Look up mailbox to read the Exchange Online mailbox.";
    }

    [RelayCommand]
    private async Task LookUpMailboxAsync()
    {
        if (!EnsureReady()) return;
        await RunAsync("Looking up mailbox… (the first Exchange Online connection can take a few seconds)", LoadCoreAsync);
    }

    [RelayCommand]
    private Task ConvertToSharedAsync() => ConvertAsync(MailboxType.Shared);

    [RelayCommand]
    private Task ConvertToRegularAsync() => ConvertAsync(MailboxType.Regular);

    private async Task ConvertAsync(MailboxType type)
    {
        if (IsBusy || !EnsureReady() || !CanConvert) return; // only Regular/Shared are convertible
        var target = type == MailboxType.Shared ? "shared" : "regular (user)";
        var note = type == MailboxType.Shared
            ? "The account can then be unlicensed without losing the mailbox."
            : "The mailbox becomes a normal user mailbox again (it needs a license to be usable).";
        if (!_dialogs.Confirm("Convert mailbox", $"Convert the mailbox for “{TargetLabel}” to a {target} mailbox?", new[] { note }))
            return;

        await RunWriteAsync($"Converting mailbox to {target}…", $"Converted mailbox to {target}.",
            () => _exchange.ConvertMailboxAsync(_identity!, type));
    }

    [RelayCommand]
    private async Task SetForwardingAsync()
    {
        if (IsBusy || !EnsureReady()) return;

        var picked = _dialogs.PickMailboxRecipient($"Forward “{TargetLabel}” to…");
        if (picked is null) return;

        var deliverNote = DeliverAndForward
            ? "A copy will also be kept in the mailbox."
            : "Mail will be forwarded only (not kept in the mailbox).";
        if (!_dialogs.Confirm("Set forwarding", $"Forward mail for “{TargetLabel}” to “{picked.DisplayName}”?", new[] { deliverNote }))
            return;

        await RunWriteAsync("Setting forwarding…", $"Forwarding set to {picked.DisplayName}.",
            () => _exchange.SetForwardingAsync(_identity!, picked.Identity, DeliverAndForward));
    }

    [RelayCommand]
    private async Task ClearForwardingAsync()
    {
        if (IsBusy || !EnsureReady()) return;
        if (!_dialogs.Confirm("Clear forwarding", $"Clear mailbox forwarding for “{TargetLabel}”?", new[] { "Forwarding will be removed." }))
            return;

        await RunWriteAsync("Clearing forwarding…", "Forwarding cleared.",
            () => _exchange.ClearForwardingAsync(_identity!));
    }

    [RelayCommand]
    private async Task AddDelegateAsync()
    {
        if (IsBusy || !EnsureReady()) return;
        var access = BuildGrantAccess();
        if (access == DelegateAccess.None)
        {
            StatusMessage = "Select at least one permission to grant (Full Access / Send As / Send on Behalf).";
            return;
        }

        var picked = _dialogs.PickMailboxRecipient($"Delegate access to “{TargetLabel}” — pick who gets access");
        if (picked is null) return;

        if (!_dialogs.Confirm("Add delegate", $"Grant “{picked.DisplayName}” access to “{TargetLabel}”?", DescribeAccess(access, GrantAutoMapping)))
            return;

        await RunWriteAsync("Adding delegate…", $"Granted {picked.DisplayName} access.",
            () => _exchange.AddDelegateAsync(_identity!, picked.Identity, access, GrantAutoMapping), refreshOnFailure: true);
    }

    [RelayCommand]
    private async Task RemoveDelegateAsync(MailboxDelegate? del)
    {
        if (del is null || IsBusy || !EnsureReady()) return;
        var access = del.Access;
        if (access == DelegateAccess.None) return;
        if (!_dialogs.Confirm("Remove delegate", $"Remove “{del.DisplayName}”’s access to “{TargetLabel}”?", DescribeAccess(access, false)))
            return;

        await RunWriteAsync("Removing delegate…", $"Removed {del.DisplayName}’s access.",
            () => _exchange.RemoveDelegateAsync(_identity!, del.Identity, access), refreshOnFailure: true);
    }

    [RelayCommand]
    private async Task ChangeDelegateAsync(MailboxDelegate? del)
    {
        if (del is null || IsBusy || !EnsureReady()) return;

        var result = _dialogs.EditDelegateAccess(del.DisplayName, del.Access);
        if (result is null) return;
        var (newAccess, autoMapping) = result.Value;

        var toGrant = newAccess & ~del.Access;   // permissions to add
        var toRemove = del.Access & ~newAccess;   // permissions to take away
        if (toGrant == DelegateAccess.None && toRemove == DelegateAccess.None)
        {
            StatusMessage = $"No change to {del.DisplayName}’s access.";
            return;
        }

        var lines = new List<string>();
        foreach (var p in DescribeAccess(toGrant, autoMapping)) lines.Add("Grant: " + p);
        foreach (var p in DescribeAccess(toRemove, false)) lines.Add("Remove: " + p);
        if (!_dialogs.Confirm("Change delegate access", $"Update “{del.DisplayName}”’s access to “{TargetLabel}”?", lines))
            return;

        await RunWriteAsync("Updating delegate…", $"Updated {del.DisplayName}’s access.", async () =>
        {
            if (toGrant != DelegateAccess.None) await _exchange.AddDelegateAsync(_identity!, del.Identity, toGrant, autoMapping);
            if (toRemove != DelegateAccess.None) await _exchange.RemoveDelegateAsync(_identity!, del.Identity, toRemove);
        }, refreshOnFailure: true);
    }

    private DelegateAccess BuildGrantAccess() =>
        (GrantFullAccess ? DelegateAccess.FullAccess : 0)
        | (GrantSendAs ? DelegateAccess.SendAs : 0)
        | (GrantSendOnBehalf ? DelegateAccess.SendOnBehalf : 0);

    private static IEnumerable<string> DescribeAccess(DelegateAccess access, bool autoMapping)
    {
        if (access.HasFlag(DelegateAccess.FullAccess)) yield return "Full Access" + (autoMapping ? " (auto-mapped in Outlook)" : "");
        if (access.HasFlag(DelegateAccess.SendAs)) yield return "Send As";
        if (access.HasFlag(DelegateAccess.SendOnBehalf)) yield return "Send on Behalf";
    }

    /// <summary>Reads the mailbox and populates the display fields (or sets a not-found status).</summary>
    private async Task LoadCoreAsync()
    {
        if (_onPremSid is { } sid)
        {
            // Once per target: every later action uses the UPN this finds.
            _onPremSid = null;
            try { _identity = (await CloudUserLookup.ResolveAsync(_graph, sid, _identity)).Upn ?? _identity; }
            catch (Exception ex) { AppLog.Instance.Warn($"Could not look the user up by SID; using {_identity}: {ex.Message}"); }
        }
        var mb = await _exchange.GetMailboxAsync(_identity!);
        if (mb is null)
        {
            HasResult = false;
            ClearDetail();
            StatusMessage = $"No Exchange Online mailbox found for {_identity}.";
            return;
        }

        DisplayName = mb.DisplayName;
        PrimarySmtpAddress = mb.PrimarySmtpAddress;
        MailboxTypeText = mb.Type.ToString();
        CanConvert = mb.Type is MailboxType.Regular or MailboxType.Shared;
        Forwarding = mb.HasForwarding
            ? mb.ForwardingAddress + (mb.DeliverToMailboxAndForward ? " (also delivered to mailbox)" : " (forward only)")
            : "(none)";
        DeliverAndForward = mb.DeliverToMailboxAndForward; // mirror current state so re-pointing keeps retention

        // Delegates are best-effort: a listing hiccup shouldn't blank the mailbox view.
        Delegates.Clear();
        try { foreach (var dg in await _exchange.GetDelegatesAsync(_identity!)) Delegates.Add(dg); }
        catch (Exception ex) { AppLog.Instance.Warn("Could not list mailbox delegates: " + ex.Message); }
        DelegatesHeader = Delegates.Count == 0 ? "Delegates — none configured" : $"Delegates ({Delegates.Count})";

        HasResult = true;
        StatusMessage = $"Showing the Exchange Online mailbox for {(string.IsNullOrWhiteSpace(mb.DisplayName) ? _identity : mb.DisplayName)}.";
    }

    /// <summary>Guards actions: configured + signed in + a mailbox identity present. Sets a status if not.</summary>
    private bool EnsureReady()
    {
        RefreshStatus();
        return _exchange.IsConfigured && _graph.IsSignedIn && _identity is not null;
    }

    /// <summary>Runs an async action with the busy flag + a status line, humanizing failures.</summary>
    private async Task RunAsync(string busyStatus, Func<Task> action)
    {
        if (IsBusy) return;
        IsBusy = true;
        StatusMessage = busyStatus;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            // ExchangeException messages are already humanized (missing consent/RBAC, not found, …); others fall back.
            AppLog.Instance.Error("Exchange Online action failed.", ex);
            StatusMessage = "Failed: " + ex.Message;
        }
        finally { IsBusy = false; }
    }

    /// <summary>Runs a write, then re-reads the mailbox — reporting a write failure ("Failed: …") distinctly
    /// from a post-write refresh failure (the change DID apply, but the view couldn't refresh), so a succeeded
    /// write is never mislabelled as failed.</summary>
    private async Task RunWriteAsync(string busyStatus, string successStatus, Func<Task> write, bool refreshOnFailure = false)
    {
        if (IsBusy) return;
        IsBusy = true;
        StatusMessage = busyStatus;
        try
        {
            await write();
        }
        catch (Exception ex)
        {
            AppLog.Instance.Error("Exchange Online write failed.", ex);
            var msg = "Failed: " + ex.Message;
            // A delegate write can partially apply (several sub-permissions), so refresh the view on failure
            // to reflect what actually took effect rather than hiding it behind a bare "Failed".
            if (refreshOnFailure)
            {
                try { await LoadCoreAsync(); msg += " (view refreshed — some changes may have applied)"; }
                catch { /* keep the failure message */ }
            }
            StatusMessage = msg;
            IsBusy = false;
            return;
        }

        // The write committed; a failure from here on is only a display-refresh problem.
        try
        {
            await LoadCoreAsync();
            StatusMessage = successStatus;
        }
        catch (Exception ex)
        {
            AppLog.Instance.Warn("Post-write mailbox refresh failed: " + ex.Message);
            StatusMessage = successStatus + " — couldn't refresh the view; click Look up mailbox.";
        }
        finally { IsBusy = false; }

        // The mailbox itself changed, not just this tab. A host showing its own view of the same mailbox is
        // now asserting the state before the write, and only it knows how to put that right.
        MailboxChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised after a write commits, so a host pane can re-read what it shows of the same mailbox.</summary>
    public event EventHandler? MailboxChanged;
}
