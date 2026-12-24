using UnifiedDirectoryManager.Models;
using UnifiedDirectoryManager.Services;
using UnifiedDirectoryManager.ViewModels;

namespace UnifiedDirectoryManager.TestSupport;

/// <summary>
/// A deliberately inert IDialogService. Every call throws by name, except the two confirmations, which
/// answer with whatever the test set.
///
/// The confirmations are the exception because they sit in the middle of write paths: a save asks before it
/// sends, so a test of what a save does cannot get past the first line without one. Every other member
/// opens a window, which a test has no business doing — reaching one means the test wandered off its path,
/// and it should say so loudly rather than quietly receive a null.
///
/// Every member is virtual, so a test that needs one more answer derives and overrides just that.
/// </summary>
public class InertDialogService : IDialogService
{
    private static Exception Unused([System.Runtime.CompilerServices.CallerMemberName] string? member = null) =>
        new NotSupportedException($"InertDialogService.{member} was called but is not stubbed.");

    /// <summary>What <see cref="Confirm"/> answers. True by default: a test that reaches it usually wants
    /// the operation to proceed, and a test of the refusal path can say so explicitly.</summary>
    public bool ConfirmAnswer { get; set; } = true;

    /// <summary>Answers for the next confirmations, in order, used before falling back to <see cref="ConfirmAnswer"/>:
    /// for a path that asks twice and is told yes, then no.</summary>
    public Queue<bool> NextConfirmAnswers { get; } = new();

    private bool Answer() => NextConfirmAnswers.TryDequeue(out var next) ? next : ConfirmAnswer;

    /// <summary>Every confirmation asked for, as (title, heading), in order.</summary>
    public List<(string Title, string Heading)> Confirmations { get; } = new();

    /// <summary>
    /// What <see cref="PromptSaveFile"/> answers. Null — the default — is the operator cancelling the save
    /// dialog, which is the case a caller most often gets wrong.
    /// </summary>
    public string? SaveFilePath { get; set; }

    /// <summary>Every save prompt offered, so a test can assert the name and folder suggested.</summary>
    public List<(string Filter, string DefaultFileName, string? InitialDirectory)> SaveFilePrompts { get; } = new();

    /// <summary>The lines of every confirmation, in the same order as <see cref="Confirmations"/>.</summary>
    public List<List<string>> ConfirmationLines { get; } = new();

    public virtual bool Confirm(string title, string heading, IEnumerable<string> lines)
    {
        Confirmations.Add((title, heading));
        ConfirmationLines.Add(lines.ToList());
        return Answer();
    }

    /// <summary>Whether the operator ticks "Save a log of these changes" in <see cref="ConfirmSave"/>. Off, as it starts.</summary>
    public bool SaveLogAnswer { get; set; }

    /// <summary>How many of <see cref="Confirmations"/> were save confirmations, which offer the log checkbox.</summary>
    public int SaveConfirmations { get; private set; }

    /// <summary>Recorded and answered as <see cref="Confirm"/> is, so a save counts as one confirmation either way.</summary>
    public virtual bool? ConfirmSave(string title, string heading, IEnumerable<string> lines)
    {
        SaveConfirmations++;
        Confirmations.Add((title, heading));
        ConfirmationLines.Add(lines.ToList());
        return Answer() ? SaveLogAnswer : null;
    }

    /// <summary>The folder logs are offered in.</summary>
    public string OperationLogFolder { get; set; } = "(the standard log folder)";

    /// <summary>What <see cref="ShowRenameGroup"/> returns: null is the operator cancelling the dialog.</summary>
    public GroupRenameOutcome? RenameOutcome { get; set; }

    /// <summary>Every group the rename dialog was opened for, in order.</summary>
    public List<GroupRenameSource> RenameRequests { get; } = new();

    public virtual bool ConfirmWithPhrase(string title, string heading, IEnumerable<string> lines, string requiredPhrase)
    {
        Confirmations.Add((title, heading));
        return ConfirmAnswer;
    }

    /// <summary>What <see cref="PickObjects"/> returns. Null means the call was not expected, and throws.</summary>
    public IReadOnlyList<AdObjectRow>? PickedObjects { get; set; }

    /// <summary>What <see cref="PickGroupsHybrid"/> returns. Null means the call was not expected, and throws.</summary>
    public IReadOnlyList<GroupRef>? PickedGroups { get; set; }

    public virtual IReadOnlyList<AdObjectRow>? PickObjects(string title, AdObjectType type, bool multiSelect) => PickedObjects ?? throw Unused();
    public virtual IReadOnlyList<GroupRef>? PickGroupsHybrid(string title) => PickedGroups ?? throw Unused();
    public virtual IReadOnlyList<CloudObjectRow>? PickCloudMembers(string title) => throw Unused();
    public virtual IReadOnlyList<CloudSku>? PickLicenses(string title, IReadOnlyList<CloudSku> candidates) => throw Unused();
    public virtual IReadOnlyList<CloudGroup>? PickCloudGroups(string title) => throw Unused();
    public virtual MailboxRecipient? PickMailboxRecipient(string title) => throw Unused();
    public virtual IReadOnlyList<MailboxRecipient>? PickMailboxRecipients(string title, IReadOnlyList<MailboxRecipient>? initial = null) => throw Unused();
    public virtual void ShowDistributionGroupMembers(string identity, string groupName, bool isSynced) => throw Unused();
    public virtual IReadOnlyList<MemberCandidate>? PasteMembers(string title, MemberBackend backend, IEnumerable<string> alreadyMembers, string? selfIdentity) => throw Unused();
    /// <summary>What <see cref="PickContainer"/> returns. Null means the call was not expected, and throws.</summary>
    public string? PickedContainer { get; set; }

    public virtual string? PickContainer(string? initialDn) => PickedContainer ?? throw Unused();
    public virtual IReadOnlyList<string>? PickContainers(IEnumerable<string> initialDns) => throw Unused();
    /// <summary>When true, <see cref="Alert"/> records instead of throwing. Off by default: an unexpected alert
    /// usually means the test wandered off its path.</summary>
    public bool RecordAlerts { get; set; }

    /// <summary>Alerts shown, as (title, message), when <see cref="RecordAlerts"/> is on.</summary>
    public List<(string Title, string Message)> Alerts { get; } = new();

    public virtual void Alert(string title, string message)
    {
        if (!RecordAlerts) throw Unused();
        Alerts.Add((title, message));
    }

    /// <summary>What <see cref="AskUnsavedChanges"/> answers. Cancel by default, which loses nothing.</summary>
    public UnsavedChoice UnsavedAnswer { get; set; } = UnsavedChoice.Cancel;

    /// <summary>Every unsaved-changes prompt, as (heading, lines), in order.</summary>
    public List<(string Heading, IReadOnlyList<string> Lines)> UnsavedPrompts { get; } = new();

    public virtual UnsavedChoice AskUnsavedChanges(string title, string heading, IEnumerable<string> lines)
    {
        UnsavedPrompts.Add((heading, lines.ToList()));
        return UnsavedAnswer;
    }
    public virtual void ShowBulkResult(BulkResult result) => throw Unused();
    public virtual BulkResult ShowScenarioRun(Scenario scenario, IReadOnlyList<AdObjectRow> targets, IList<string>? operationLog) => throw Unused();
    public virtual void ShowNewUser(string? defaultOuDn, Action onCreated) => throw Unused();
    public virtual void ShowBulkCreateUsers(string? defaultOuDn, Action onCreated) => throw Unused();
    public virtual void ShowBulkCreateReport(BulkCreateReport report) => throw Unused();
    public virtual void CaptureBatchUser(UserTemplate? defaultTemplate, string? defaultOuDn, string? upnSuffix, BulkCreateRowViewModel? existing, Action<BulkCreateRowViewModel> onCaptured) => throw Unused();
    public virtual void ShowTemplateEditor() => throw Unused();
    public virtual void ShowCopyUserToTemplate(string userDistinguishedName) => throw Unused();
    public virtual void ShowCopyUser(string sourceUserDistinguishedName, Action onCreated) => throw Unused();
    public virtual bool ShowCopyGroupsToUser(string sourceUserDistinguishedName) => throw Unused();
    public virtual void ShowScenarioEditor(Action onChanged) => throw Unused();
    public virtual void ShowReadme() => throw Unused();
    public virtual void ShowEntraSync() => throw Unused();
    /// <summary>
    /// Tab headers Settings was asked to open on, newest last; null means “whatever is first”. Recorded
    /// rather than refused because the toolbar’s own right-click is supposed to land on its own page,
    /// and a test cannot check that against a method that throws.
    /// </summary>
    public List<string?> SettingsTabsOpened { get; } = new();

    /// <summary>How many times the Deleted Objects window was asked for.</summary>
    public int DeletedObjectsShown { get; private set; }

    public virtual void ShowDeletedObjects() => DeletedObjectsShown++;

    public virtual void ShowSettings(Action onReconnected, string? openOnTab = null) =>
        SettingsTabsOpened.Add(openOnTab);
    public virtual void ShowCloudObjectProperties(CloudObjectRow row) => throw Unused();
    public virtual void ShowOuProperties(string distinguishedName, string name) => throw Unused();
    public virtual void ShowAdObjectProperties(string distinguishedName, AdObjectType type) => throw Unused();
    public virtual string? ShowNewOu(string parentDn) => throw Unused();
    public virtual string? ShowNewGroup(string? parentDn) => throw Unused();
    public virtual SearchQuery? ShowAdvancedSearch(string defaultBaseDn, SavedSearchPinning? pinning = null) => throw Unused();
    public virtual bool ShowBulkEdit(IReadOnlyList<AdObjectRow> rows) => throw Unused();
    public virtual IReadOnlyList<string>? EditMultiValue(string friendlyName, IEnumerable<string> values) => throw Unused();
    public virtual void OpenObjectEditor(string distinguishedName, AdObjectType type, string title, Action onChanged) => throw Unused();
    public virtual PasswordResetRequest? PromptPasswordReset(string accountTitle) => throw Unused();
    public virtual string? PromptSaveFile(string filter, string defaultFileName, string? initialDirectory = null)
    {
        SaveFilePrompts.Add((filter, defaultFileName, initialDirectory));
        return SaveFilePath;
    }
    public virtual string? PromptOpenFile(string filter) => throw Unused();
    public virtual (DelegateAccess Access, bool AutoMapping)? EditDelegateAccess(string delegateName, DelegateAccess current) => throw Unused();
    public virtual (string Id, string Name, bool FromExchange)? ShowNewCloudGroup(CloudGroupType? initialType) => throw Unused();
    public virtual GroupRenameOutcome? ShowRenameGroup(GroupRenameSource source)
    {
        RenameRequests.Add(source);
        return RenameOutcome;
    }

    /// <summary>What <see cref="ShowRenameUser"/> returns: null is the operator cancelling the dialog.</summary>
    public UserRenameOutcome? UserRenameOutcome { get; set; }

    /// <summary>Every user the rename dialog was opened for, in order.</summary>
    public List<UserRenameSource> UserRenameRequests { get; } = new();

    public virtual UserRenameOutcome? ShowRenameUser(UserRenameSource source)
    {
        UserRenameRequests.Add(source);
        return UserRenameOutcome;
    }

    /// <summary>The delete confirmation. Answers ConfirmAnswer, and never asks to record the deletion.</summary>
    public virtual bool? ConfirmDelete(string title, string heading, IEnumerable<string> lines,
                                       string? requiredPhrase, bool offerRecord, bool recordDefault)
    {
        Confirmations.Add((title, heading));
        return ConfirmAnswer ? false : (bool?)null;
    }

    public virtual void ShowLogViewer() => throw Unused();
    public virtual void ShowAbout() => throw Unused();
}
