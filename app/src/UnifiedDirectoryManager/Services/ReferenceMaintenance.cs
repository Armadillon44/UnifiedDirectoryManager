using UnifiedDirectoryManager.Models;

namespace UnifiedDirectoryManager.Services;

/// <summary>What a sweep over the stored templates and scenarios did.</summary>
/// <param name="Ran">False when it could not run (not connected to AD), so nothing below means anything.</param>
/// <param name="Saved">How many templates and scenarios were rewritten.</param>
/// <param name="Missing">One line per stored group that could not be found, naming where it is stored.</param>
public sealed record GroupLinkSweep(bool Ran, int Saved, IReadOnlyList<string> Missing)
{
    public static GroupLinkSweep Skipped { get; } = new(false, 0, Array.Empty<string>());
}

/// <summary>
/// Keeps the directory references stored in templates and scenarios current, across every file in the two stores:
/// on-prem groups (per-list logic in <see cref="GroupLinks"/>), a template's default manager, cloud group names,
/// and scenario forwarding targets. This decides when each runs and saves what it changed.
/// </summary>
/// <remarks>
/// Runs at three moments. After connecting to AD, to give older files their GUIDs while their DNs still resolve
/// and to follow groups renamed or moved since the last session (in ADUC as much as here). After the template
/// or scenario editor closes, so a newly added group gets its GUID straight away. And after this app renames a
/// group, through <see cref="RetargetGroupAsync"/>, which needs no lookup because it already knows both DNs.
/// </remarks>
public sealed class ReferenceMaintenance
{
    private readonly IDirectoryService _directory;
    private readonly ITemplateStore _templates;
    private readonly IScenarioStore _scenarios;

    /// <summary>One pass at a time: two sweeps saving the same file would race.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ReferenceMaintenance(IDirectoryService directory, ITemplateStore templates, IScenarioStore scenarios)
    {
        _directory = directory;
        _templates = templates;
        _scenarios = scenarios;
    }

    /// <summary>
    /// Resolves every stored on-prem group reference, records missing GUIDs, moves DNs to where their groups are
    /// now, and saves the files that changed. Never throws: a sweep that fails leaves the files as they were.
    /// </summary>
    public async Task<GroupLinkSweep> UpgradeAllAsync(CancellationToken cancellationToken = default)
    {
        if (!_directory.IsConnected) return GroupLinkSweep.Skipped;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var saved = 0;
            var missing = new List<string>();

            foreach (var template in _templates.LoadAll())
            {
                var changed = false;
                if (template.GroupDns.Count > 0 || template.GroupGuids.Count > 0)
                {
                    var r = await GroupLinks.ResolveAsync(_directory, template.GroupDns, template.GroupGuids, cancellationToken);
                    missing.AddRange(r.Missing.Select(dn => $"Template “{template.Name}”: {NameResolver.RdnFallback(dn)} ({dn})"));
                    changed = r.Changed;
                }
                changed |= await ResolveManagerAsync(template, missing, cancellationToken);
                if (!changed) continue;
                _templates.Save(template, template.Name);
                saved++;
            }

            foreach (var scenario in _scenarios.LoadAll())
            {
                var changed = false;
                foreach (var step in scenario.Steps)
                {
                    if (step.GroupDns.Count == 0 && step.GroupGuids.Count == 0) continue;
                    var r = await GroupLinks.ResolveAsync(_directory, step.GroupDns, step.GroupGuids, cancellationToken);
                    missing.AddRange(r.Missing.Select(dn => $"Scenario “{scenario.Name}”: {NameResolver.RdnFallback(dn)} ({dn})"));
                    changed |= r.Changed;
                }
                if (!changed) continue;
                _scenarios.Save(scenario, scenario.Name);
                saved++;
            }

            if (saved > 0) AppLog.Instance.Info($"Stored references: updated {saved} template(s)/scenario(s).");
            foreach (var line in missing) AppLog.Instance.Warn("Stored reference not found — " + line);
            return new GroupLinkSweep(true, saved, missing);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Instance.Warn("Could not update the group references in templates and scenarios: " + ex.Message);
            return GroupLinkSweep.Skipped;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// A template's default manager, kept by GUID the way its groups are: followed to its new DN after a rename
    /// or move, reported when it has been deleted, and given its GUID on the first pass. True when it changed.
    /// </summary>
    private async Task<bool> ResolveManagerAsync(UserTemplate template, List<string> missing, CancellationToken ct)
    {
        if (!template.AttributeDefaults.TryGetValue("manager", out var dn) || string.IsNullOrWhiteSpace(dn))
        {
            if (template.ManagerGuid is null) return false;
            template.ManagerGuid = null; // nothing left for it to identify
            return true;
        }
        string Line() => $"Template “{template.Name}”: manager {NameResolver.RdnFallback(dn)} ({dn})";
        if (!string.IsNullOrWhiteSpace(template.ManagerGuid))
        {
            // GUID only, as for groups: whoever now holds the old DN is a different person.
            var now = await _directory.FindDnByGuidAsync(template.ManagerGuid, ct);
            if (now is null) { missing.Add(Line()); return false; }
            if (string.Equals(now, dn, StringComparison.Ordinal)) return false;
            template.AttributeDefaults["manager"] = now;
            return true;
        }
        var learnt = await _directory.GetObjectGuidAsync(dn, ct);
        if (learnt is null) { missing.Add(Line()); return false; }
        template.ManagerGuid = learnt;
        return true;
    }

    /// <summary>
    /// After this app moves a user or a group: finds its GUID and points the templates and scenarios that use it at
    /// the new DN. A reference that carries the GUID would be found anyway, but one written before GUIDs were stored
    /// names only the old DN, and after the move nothing else could find it. Never throws: the move succeeded.
    /// </summary>
    public async Task RetargetMovedAsync(string oldDn, string newDn, bool isGroup)
    {
        try
        {
            var guid = await _directory.GetObjectGuidAsync(newDn);
            if (guid is null) return;
            if (isGroup) await RetargetGroupAsync(guid, oldDn, newDn);
            else await RetargetUserAsync(guid, oldDn, newDn, oldPrimary: null, newPrimary: null, newDisplayName: string.Empty);
        }
        catch (Exception ex) { AppLog.Instance.Warn($"Could not update templates and scenarios for {newDn}: {ex.Message}"); }
    }

    /// <summary>
    /// After this app renames or moves a user: points every template that has the user as its default manager at
    /// the new DN, and, when the primary address changed, every scenario that forwards mail to the user at the new
    /// address. Returns how many files were rewritten.
    /// </summary>
    /// <param name="newPrimary">The primary address after the rename; null when it did not change.</param>
    public async Task<int> RetargetUserAsync(string userGuid, string oldDn, string newDn,
        string? oldPrimary, string? newPrimary, string newDisplayName)
    {
        await _gate.WaitAsync(); // asynchronously, for the reason given on RetargetGroupAsync
        try
        {
            var saved = 0;
            if (!string.Equals(oldDn, newDn, StringComparison.Ordinal))
                foreach (var template in _templates.LoadAll())
                {
                    if (!template.AttributeDefaults.TryGetValue("manager", out var dn)
                        || !string.Equals(dn, oldDn, StringComparison.OrdinalIgnoreCase)) continue;
                    // A different person at the old DN (a stale entry from before the GUID) is not this user.
                    if (template.ManagerGuid is { } g && !string.Equals(g, userGuid, StringComparison.OrdinalIgnoreCase)) continue;
                    template.AttributeDefaults["manager"] = newDn;
                    template.ManagerGuid = userGuid;
                    _templates.Save(template, template.Name);
                    saved++;
                }

            if (!string.IsNullOrWhiteSpace(oldPrimary))
                foreach (var scenario in _scenarios.LoadAll())
                {
                    var changed = false;
                    foreach (var fwd in scenario.Steps.Select(s => s.ForwardingTarget).OfType<ForwardingTargetRef>())
                    {
                        if (!string.Equals(fwd.Identity, oldPrimary, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!string.IsNullOrWhiteSpace(newPrimary)) fwd.Identity = newPrimary;
                        fwd.Name = newDisplayName;
                        changed = true;
                    }
                    if (!changed) continue;
                    _scenarios.Save(scenario, scenario.Name);
                    saved++;
                }

            if (saved > 0) AppLog.Instance.Info($"Pointed {saved} template(s)/scenario(s) at the renamed user {newDn}.");
            return saved;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// After this app renames or moves an on-prem group: points every template and scenario reference to it at
    /// its new DN. Returns how many files were rewritten.
    /// </summary>
    /// <remarks>
    /// Waits for the lock asynchronously, never by blocking. A sweep started from the UI thread holds the lock
    /// while its directory lookups come back to that same thread; blocking the thread for the lock would stop
    /// those from ever arriving, and the window would freeze for good.
    /// </remarks>
    public async Task<int> RetargetGroupAsync(string groupGuid, string oldDn, string newDn)
    {
        await _gate.WaitAsync();
        try
        {
            var saved = 0;
            foreach (var template in _templates.LoadAll())
            {
                if (!GroupLinks.Retarget(template.GroupDns, template.GroupGuids, groupGuid, oldDn, newDn)) continue;
                _templates.Save(template, template.Name);
                saved++;
            }
            foreach (var scenario in _scenarios.LoadAll())
            {
                var changed = false;
                foreach (var step in scenario.Steps)
                    changed |= GroupLinks.Retarget(step.GroupDns, step.GroupGuids, groupGuid, oldDn, newDn);
                if (!changed) continue;
                _scenarios.Save(scenario, scenario.Name);
                saved++;
            }
            if (saved > 0) AppLog.Instance.Info($"Pointed {saved} template(s)/scenario(s) at {newDn}.");
            return saved;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// After this app renames a cloud group: refreshes the name templates and scenarios show for it and, for an
    /// Exchange group whose primary address changed, the address a template adds members through. Cloud groups
    /// are stored by object ID, which a rename does not change, so this keeps the display honest rather than
    /// repairing a link. Returns how many files were rewritten.
    /// </summary>
    /// <param name="groupId">The Entra object ID (an Exchange group's ExternalDirectoryObjectId).</param>
    /// <param name="oldSmtp">The primary address before the rename, matched for references that hold no ID.</param>
    /// <param name="newSmtp">The primary address after the rename; null when it did not change.</param>
    public async Task<int> RefreshCloudGroupAsync(string groupId, string newName, string? oldSmtp, string? newSmtp)
    {
        bool IsThis(string? id, string? smtp) =>
            (!string.IsNullOrWhiteSpace(groupId) && string.Equals(id, groupId, StringComparison.OrdinalIgnoreCase))
            || (string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(oldSmtp)
                && string.Equals(smtp, oldSmtp, StringComparison.OrdinalIgnoreCase));

        await _gate.WaitAsync(); // asynchronously, for the reason given on RetargetGroupAsync
        try
        {
            var saved = 0;
            foreach (var template in _templates.LoadAll())
            {
                var changed = false;
                foreach (var g in template.CloudGroups.Where(g => IsThis(g.Id, null) && g.Name != newName))
                { g.Name = newName; changed = true; }
                foreach (var g in template.DistributionGroups.Where(g => IsThis(g.Id, g.Smtp)))
                {
                    if (g.Name != newName) { g.Name = newName; changed = true; }
                    if (!string.IsNullOrWhiteSpace(newSmtp) && !string.Equals(g.Smtp, newSmtp, StringComparison.OrdinalIgnoreCase))
                    { g.Smtp = newSmtp; changed = true; }
                }
                if (!changed) continue;
                _templates.Save(template, template.Name);
                saved++;
            }
            foreach (var scenario in _scenarios.LoadAll())
            {
                var changed = false;
                foreach (var step in scenario.Steps)
                {
                    foreach (var g in step.CloudGroups.Where(g => IsThis(g.Id, null) && g.Name != newName))
                    { g.Name = newName; changed = true; }
                    // A distribution list can be a forwarding target; it is stored by its primary address.
                    if (step.ForwardingTarget is { } fwd && !string.IsNullOrWhiteSpace(oldSmtp)
                        && string.Equals(fwd.Identity, oldSmtp, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(newSmtp)) fwd.Identity = newSmtp;
                        fwd.Name = newName;
                        changed = true;
                    }
                }
                if (!changed) continue;
                _scenarios.Save(scenario, scenario.Name);
                saved++;
            }
            if (saved > 0) AppLog.Instance.Info($"Refreshed “{newName}” in {saved} template(s)/scenario(s).");
            return saved;
        }
        finally { _gate.Release(); }
    }
}
