using System.Globalization;
using System.IO;
using System.Text;
using UnifiedDirectoryManager.Models;

namespace UnifiedDirectoryManager.Services;

/// <summary>One property a save changes, as a reader of the log needs it: what it was and what it became.</summary>
/// <param name="Label">The friendly name, e.g. "Job title".</param>
/// <param name="Key">The real attribute name, shown in brackets. Null for a setting that is not one attribute.</param>
/// <param name="Before">The previous values; empty when it was not set.</param>
/// <param name="After">The new values; empty when it is being cleared.</param>
public sealed record PropertyEdit(string Label, string? Key, IReadOnlyList<string> Before, IReadOnlyList<string> After)
{
    /// <summary>
    /// Describes a change to one object, with the stored forms nobody can read (dates, group types, distinguished
    /// names) spelled out.
    /// </summary>
    /// <param name="before">The attribute's values as stored, before the change. Not used for a yes/no setting,
    /// where a change can only have been from the other state.</param>
    public static PropertyEdit From(PendingChange change, IReadOnlyList<string> before)
    {
        static PropertyEdit Switch(string label, bool on) =>
            new(label, null, new[] { on ? "off" : "on" }, new[] { on ? "on" : "off" });

        switch (change.Op)
        {
            case ChangeOp.Protect or ChangeOp.Unprotect:
                return Switch("Protect from accidental deletion", change.Op == ChangeOp.Protect);
            case ChangeOp.SetPasswordNeverExpires or ChangeOp.UnsetPasswordNeverExpires:
                return Switch("Password never expires", change.Op == ChangeOp.SetPasswordNeverExpires);
            case ChangeOp.SetCannotChangePassword or ChangeOp.UnsetCannotChangePassword:
                return Switch("User cannot change password", change.Op == ChangeOp.SetCannotChangePassword);
        }

        var ldap = change.LdapName;
        var after = change.Op == ChangeOp.Clear ? new List<string>() : change.Values;
        // No stored expiry and a stored "never" are the same thing to the account.
        if (ldap.Equals("accountExpires", StringComparison.OrdinalIgnoreCase) && before.Count == 0) before = new[] { "0" };
        return new PropertyEdit(AttributeCatalog.Friendly(ldap), ldap,
            before.Where(v => !string.IsNullOrEmpty(v)).Select(v => Readable(ldap, v)).ToList(),
            after.Where(v => !string.IsNullOrEmpty(v)).Select(v => Readable(ldap, v)).ToList());
    }

    private static string Readable(string ldapName, string value)
    {
        if (ldapName.Equals("accountExpires", StringComparison.OrdinalIgnoreCase))
        {
            if (!long.TryParse(value, out var ticks)) return value;
            if (ticks is 0 or long.MaxValue) return "Never";
            try { return DateTime.FromFileTimeUtc(ticks).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture); }
            catch (ArgumentOutOfRangeException) { return value; }
        }
        if (ldapName.Equals("groupType", StringComparison.OrdinalIgnoreCase) && GroupTypeClassifier.Describe(value) is { Length: > 0 } type)
            return type;
        // Name first, then the DN: the name is what a person reads, the DN is what puts it back.
        return AttributeCatalog.Meta(ldapName).IsDnValued ? $"{NameResolver.RdnFallback(value)}  —  {value}" : value;
    }
}

/// <summary>
/// The optional record of one Save: every change, the value it replaced, and whether it went in. Laid out like a
/// scenario's operation log and kept in the same folder, so a ticket's paperwork reads as one format.
/// </summary>
/// <remarks>
/// Filled in as the save runs, from what each write did rather than from what was asked for, and written to
/// disk whether or not everything succeeded: a save that stopped halfway is the one most worth having a record
/// of. Values of attributes whose name marks them as secret are withheld here, at the one place that prints
/// values, so no caller can forget to.
/// </remarks>
public sealed class ChangeLog
{
    public const string FileFilter = "Log files (*.log)|*.log|Text files (*.txt)|*.txt|All files (*.*)|*.*";
    public const string NotSet = "(not set)";
    /// <summary>Stands in for a previous value that could not be read, so it is never mistaken for "not set".</summary>
    public const string Unread = "(could not be read)";

    private const string EntryIndent = "    ";
    private const string DetailIndent = "         ";

    private readonly List<string> _header = new();
    private readonly List<string> _body = new();
    private int _number;
    private int _objectsFailed = -1; // -1 for a log about one object
    private int _objects;

    /// <param name="subject">What was changed, e.g. "Jane Doe (User)".</param>
    /// <param name="identity">How the directory names it: a DN, or a cloud object ID or address.</param>
    public ChangeLog(string subject, string identity) =>
        _header.AddRange(new[] { $"Object   : {subject}", $"           {identity}" });

    private ChangeLog() { }

    /// <summary>
    /// A log about many objects given the same changes. The changes are listed once at the top; then
    /// <see cref="StartObject"/> opens a block for each object, and the summary counts objects.
    /// </summary>
    public static ChangeLog ForBulkEdit(int objects, IReadOnlyList<PendingChange> changes)
    {
        var log = new ChangeLog { _objectsFailed = 0 };
        log._header.Add($"Objects  : {objects}");
        var first = true;
        foreach (var line in changes.SelectMany(Asked))
        {
            log._header.Add((first ? "Changes  : " : "           ") + line);
            first = false;
        }
        return log;

        static IEnumerable<string> Asked(PendingChange c)
        {
            switch (c.Op)
            {
                case ChangeOp.AddToGroups or ChangeOp.RemoveFromGroups:
                    return c.Values.Select(dn => $"{(c.Op == ChangeOp.AddToGroups ? "Add to" : "Remove from")} group {NameResolver.RdnFallback(dn)}");
                case ChangeOp.Enable: return new[] { "Enable account" };
                case ChangeOp.Disable: return new[] { "Disable account" };
                default:
                    var edit = PropertyEdit.From(c, Array.Empty<string>());
                    return new[] { edit.After.Count == 0 ? $"Clear {Named(edit)}" : $"Set {Named(edit)} to {string.Join("; ", Printable(edit.Key, edit.After))}" };
            }
        }
    }

    /// <summary>Starts an object's block in a log about many, numbering its entries from 1 as a scenario does.</summary>
    public void StartObject(string title, string dn)
    {
        Section(title);
        _body.Add(EntryIndent + dn);
        _number = 0;
        _objects++;
    }

    public int Succeeded { get; private set; }
    public int Failed { get; private set; }
    public int NotAttempted { get; private set; }

    /// <summary>Starts a group of entries, e.g. "Properties".</summary>
    public void Section(string title)
    {
        if (_body.Count > 0) _body.Add(string.Empty);
        _body.Add($"=== {title} ===");
    }

    /// <summary>A change that was made.</summary>
    public void Done(string what, params string[] details)
    {
        Succeeded++;
        Entry(what);
        foreach (var d in details) Detail(d);
    }

    /// <summary>A property that was written, with the value it replaced.</summary>
    public void Done(PropertyEdit edit)
    {
        Succeeded++;
        var verb = edit.After.Count == 0 ? "Cleared" : edit.Before.Count == 0 ? "Set" : "Changed";
        Entry($"{verb} {Named(edit)}");
        Values("Before : ", Printable(edit.Key, edit.Before));
        Values("After  : ", Printable(edit.Key, edit.After));
    }

    /// <summary>A property the service said already held this value, so nothing was written.</summary>
    public void AlreadyMatched(PropertyEdit edit)
    {
        Succeeded++;
        Entry($"No change needed: {Named(edit)}");
        Values("Value  : ", Printable(edit.Key, edit.After));
    }

    /// <summary>A change that was refused, or could not be tried because something it needed was missing.</summary>
    public void Fail(string what, string reason, params string[] details)
    {
        Failed++;
        Entry($"✗ FAILED — {what}");
        foreach (var d in details) Detail(d);
        Values("Reason : ", new[] { reason });
    }

    /// <summary>
    /// Property edits that were sent together and refused. One entry, because one refusal answers for all of them,
    /// and it does not claim none went in: some attributes are written separately from the rest, so an error can
    /// arrive after part of the set has been stored.
    /// </summary>
    /// <param name="noun">What each edit is called: "change" when they are not all properties.</param>
    public void Fail(IReadOnlyList<PropertyEdit> edits, string reason, string noun = "property change")
    {
        Failed++;
        if (_objectsFailed >= 0) _objectsFailed++;
        Entry($"✗ FAILED — {(edits.Count == 1 ? $"1 {noun}" : $"{edits.Count} {noun}s, sent together")}");
        Values("Reason : ", new[] { reason });
        Detail("Not confirmed as written. Reload the object to see its current values.");
        foreach (var e in edits)
            Detail($"• {Named(e)}: {string.Join("; ", Printable(e.Key, e.Before))}  →  {string.Join("; ", Printable(e.Key, e.After))}");
    }

    /// <summary>A change the save never got to, because an earlier failure stopped it.</summary>
    public void Skip(string what)
    {
        NotAttempted++;
        Entry($"NOT ATTEMPTED — {what}");
    }

    private void Entry(string text) => _body.Add($"{EntryIndent}{++_number}. {text}");

    private void Detail(string text)
    {
        foreach (var line in Lines(text)) _body.Add(DetailIndent + line);
    }

    /// <summary>A labelled value, with further values (or lines of one value) lined up beneath the first.</summary>
    private void Values(string label, IReadOnlyList<string> values)
    {
        var first = true;
        foreach (var line in values.SelectMany(Lines))
        {
            _body.Add(DetailIndent + (first ? label : new string(' ', label.Length)) + line);
            first = false;
        }
    }

    private static IEnumerable<string> Lines(string text) => (text ?? string.Empty).ReplaceLineEndings("\n").Split('\n');

    private static string Named(PropertyEdit e) =>
        string.IsNullOrWhiteSpace(e.Key) || string.Equals(e.Key, e.Label, StringComparison.OrdinalIgnoreCase)
            ? e.Label : $"{e.Label} ({e.Key})";

    private static IReadOnlyList<string> Printable(string? key, IReadOnlyList<string> values) =>
        values.Count == 0 ? new[] { NotSet }
        : OperationLog.IsSecretAttribute(key) ? new[] { OperationLog.Redacted }
        : values;

    /// <summary>
    /// The finished text. The date is formatted with the invariant culture for the reason given on
    /// <see cref="OperationLog.BuildCreationRecord"/>.
    /// </summary>
    /// <param name="directoryAccount">The account bound to Active Directory; null when it was not involved.</param>
    /// <param name="cloudAccount">The account signed in to Microsoft 365; null when it was not involved.</param>
    public string Build(string? directoryAccount, string? cloudAccount, DateTime timestamp)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Unified Directory Manager — Change Log");
        sb.AppendLine(new string('=', 64));
        foreach (var line in _header) sb.AppendLine(line);
        var accounts = new List<string>();
        if (!string.IsNullOrWhiteSpace(directoryAccount)) accounts.Add($"{directoryAccount} (Active Directory)");
        if (!string.IsNullOrWhiteSpace(cloudAccount)) accounts.Add($"{cloudAccount} (Microsoft 365)");
        sb.AppendLine($"Saved by : {(accounts.Count == 0 ? "(unknown)" : accounts[0])}");
        foreach (var a in accounts.Skip(1)) sb.AppendLine($"           {a}");
        sb.AppendLine($"Saved at : {timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
        sb.AppendLine();
        foreach (var line in _body) sb.AppendLine(line);
        sb.AppendLine();
        sb.AppendLine(new string('-', 64));
        sb.AppendLine(_objectsFailed >= 0
            ? $"Summary  : {_objects - _objectsFailed} of {_objects} object(s) succeeded, {_objectsFailed} failed."
            : $"Summary  : {Succeeded} succeeded, {Failed} failed" + (NotAttempted > 0 ? $", {NotAttempted} not attempted." : "."));
        return sb.ToString();
    }

    /// <summary>
    /// Asks where to save the log, once the changes are confirmed and before any is written. As with a scenario,
    /// closing the file dialog asks whether to go on without a log rather than deciding for the operator.
    /// </summary>
    /// <param name="path">Where to write the log; null to save without one.</param>
    /// <param name="prefix">What the suggested file name starts with.</param>
    /// <returns>False to abandon the save.</returns>
    public static bool ChoosePath(IDialogService dialogs, string title, string subject, out string? path, string prefix = "changes")
    {
        path = dialogs.PromptSaveFile(FileFilter, OperationLog.SuggestFileName(prefix, subject, DateTime.Now), dialogs.OperationLogFolder);
        if (!string.IsNullOrWhiteSpace(path)) return true;
        path = null;
        return dialogs.Confirm(title, "No log location was chosen. Save the changes without a log?", new[]
        {
            "OK saves the changes; no log file will be written.",
            "Cancel goes back without saving anything. Your changes stay on screen.",
        });
    }

    /// <summary>Writes the log. Returns why it could not be written, or null when it was. Never throws.</summary>
    public static string? TryWrite(string path, string text)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, text);
            AppLog.Instance.Info($"Saved a change log to {path}.");
            return null;
        }
        catch (Exception ex)
        {
            AppLog.Instance.Error("Failed to write a change log.", ex);
            return ex.Message;
        }
    }

    /// <summary>What to tell the operator when the log could not be written. It says nothing about the save itself.</summary>
    public static string WriteFailedMessage(string path, string reason) =>
        $"The log of these changes couldn't be saved to:\n{path}\n\n{reason}\n\nThis does not affect the changes themselves.";
}
