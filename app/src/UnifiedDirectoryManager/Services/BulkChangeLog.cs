using UnifiedDirectoryManager.Models;

namespace UnifiedDirectoryManager.Services;

/// <summary>
/// The log of a bulk edit: <see cref="ChangeLog"/> with a block per object, each saying what that object had
/// before. A bulk edit does not otherwise read the objects it changes, so the values it replaces are read for the
/// log, immediately before each object is written.
/// </summary>
public static class BulkChangeLog
{
    private const string Uac = "userAccountControl";
    private const string MemberOf = "memberOf";

    /// <summary>The attributes whose current values the log needs in order to say what these changes replaced.</summary>
    public static IReadOnlyList<string> AttributesToRead(IEnumerable<PendingChange> changes) =>
        changes.Select(c => c.Op switch
            {
                ChangeOp.Set or ChangeOp.Clear => c.LdapName,
                ChangeOp.Enable or ChangeOp.Disable => Uac,
                ChangeOp.AddToGroups or ChangeOp.RemoveFromGroups => MemberOf,
                _ => string.Empty,
            })
            .Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Fills in the log from what the run reported for each object.</summary>
    /// <param name="before">Each object's values as read before it was written, by DN. An object missing here, or
    /// null, could not be read, and its log says so instead of guessing.</param>
    public static ChangeLog Create(IReadOnlyList<AdObjectRow> targets, IReadOnlyList<PendingChange> changes,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>?> before, BulkResult result)
    {
        var log = ChangeLog.ForBulkEdit(targets.Count, changes);
        for (var i = 0; i < result.Items.Count; i++)
        {
            var item = result.Items[i];
            var type = targets.FirstOrDefault(t => string.Equals(t.DistinguishedName, item.DistinguishedName, StringComparison.OrdinalIgnoreCase))?.Type;
            log.StartObject($"{type ?? AdObjectType.Unknown}: {item.Name}", item.DistinguishedName);
            var steps = Walk(changes, before.TryGetValue(item.DistinguishedName, out var read) ? read : null).ToList();

            if (!item.Success)
            {
                log.Fail(steps.Select(s => s.Edit).ToList(), item.Error ?? "(no reason given)", "change");
                continue;
            }
            foreach (var (edit, groupDn, add) in steps)
            {
                var already = edit.Before.SequenceEqual(edit.After, StringComparer.Ordinal);
                if (groupDn is null)
                {
                    if (already) log.AlreadyMatched(edit); else log.Done(edit);
                    continue;
                }
                var name = NameResolver.RdnFallback(groupDn);
                // AD accepts adding a member twice, or removing one who is not there, as done. The log says which it was.
                if (already) log.Done($"No change needed: {(add ? "already in" : "was not in")} group {name}", groupDn);
                else log.Done($"{(add ? "Added to" : "Removed from")} group {name}", groupDn);
            }
        }
        return log;
    }

    /// <summary>
    /// The changes to one object in order, each with the value it replaces. The values move on as it goes, so a
    /// second change to the same attribute shows the first one's result as its "before".
    /// </summary>
    private static IEnumerable<(PropertyEdit Edit, string? GroupDn, bool Add)> Walk(
        IReadOnlyList<PendingChange> changes, IReadOnlyDictionary<string, IReadOnlyList<string>>? read)
    {
        var state = read is null ? null : new Dictionary<string, IReadOnlyList<string>>(read, StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> Now(string ldap) =>
            state is null ? new[] { ChangeLog.Unread } : state.TryGetValue(ldap, out var v) ? v : Array.Empty<string>();

        foreach (var c in changes)
        {
            switch (c.Op)
            {
                case ChangeOp.AddToGroups or ChangeOp.RemoveFromGroups:
                    var add = c.Op == ChangeOp.AddToGroups;
                    foreach (var dn in c.Values.Where(v => !string.IsNullOrWhiteSpace(v)))
                    {
                        var member = Now(MemberOf);
                        var isIn = member.Contains(dn, StringComparer.OrdinalIgnoreCase);
                        yield return (new PropertyEdit($"Member of group {NameResolver.RdnFallback(dn)}", null,
                            state is null ? member : new[] { isIn ? "yes" : "no" }, new[] { add ? "yes" : "no" }), dn, add);
                        if (state is not null && isIn != add)
                            state[MemberOf] = add ? member.Append(dn).ToList()
                                : member.Where(m => !string.Equals(m, dn, StringComparison.OrdinalIgnoreCase)).ToList();
                    }
                    break;

                case ChangeOp.Enable or ChangeOp.Disable:
                    var enable = c.Op == ChangeOp.Enable;
                    var account = state is null ? Now(Uac)
                        : int.TryParse(Now(Uac).FirstOrDefault(), out var flags)
                            ? new[] { AdValueFormatter.IsAccountDisabled(flags) ? "Disabled" : "Enabled" }
                            : Array.Empty<string>();
                    yield return (new PropertyEdit("Account status", null, account, new[] { enable ? "Enabled" : "Disabled" }), null, false);
                    // 512 is an ordinary enabled account, 514 the same one disabled; only the disabled bit is read here.
                    if (state is not null) state[Uac] = new[] { enable ? "512" : "514" };
                    break;

                default:
                    yield return (PropertyEdit.From(c, Now(c.LdapName)), null, false);
                    if (state is not null) state[c.LdapName] = c.Op == ChangeOp.Clear ? Array.Empty<string>() : c.Values.ToList();
                    break;
            }
        }
    }
}
