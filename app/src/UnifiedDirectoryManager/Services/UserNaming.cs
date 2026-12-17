namespace UnifiedDirectoryManager.Services;

/// <summary>
/// Rules and planning for renaming a user that need no service: what AD and Entra accept for each name, and how a
/// rename carries the user's addresses over to the new name. The address rules shared with groups live in
/// <see cref="GroupNaming"/>.
/// </summary>
public static class UserNaming
{
    /// <summary>The SAM API's upper bound on a user's pre-Windows 2000 logon name (a group's is 256).</summary>
    public const int MaxUserSam = 20;

    /// <summary>Entra's upper bound on the part of a UPN before the @.</summary>
    public const int MaxUpnPrefix = 64;

    private const string SamForbidden = "\"/\\[]:;|=,+*?<>";

    /// <summary>The characters Entra accepts in a UPN prefix besides letters and digits.</summary>
    private const string UpnPrefixExtra = "'.-_!#^~";

    /// <summary>Why AD would refuse this pre-Windows 2000 logon name for a user, or null when it would accept it.</summary>
    public static string? SamProblem(string sam)
    {
        if (string.IsNullOrWhiteSpace(sam)) return "Enter a pre-Windows 2000 logon name.";
        if (sam.Length > MaxUserSam) return $"The pre-Windows 2000 logon name is {sam.Length} characters; a user's can be at most {MaxUserSam}.";
        var bad = sam.Where(c => SamForbidden.IndexOf(c) >= 0 || char.IsControl(c)).Distinct().ToList();
        if (bad.Count > 0) return $"The pre-Windows 2000 logon name can't contain {string.Join(" ", bad.Select(c => char.IsControl(c) ? "control characters" : c.ToString()))}.";
        if (sam.TrimEnd().EndsWith('.')) return "The pre-Windows 2000 logon name can't end with a period.";
        return null;
    }

    /// <summary>
    /// Why this UPN would be refused, or null. AD accepts almost anything with an @; these are Entra's rules,
    /// because a synced user whose UPN breaks them is not given that UPN in Microsoft 365.
    /// </summary>
    public static string? UpnProblem(string upn)
    {
        var u = (upn ?? string.Empty).Trim();
        if (u.Length == 0) return "Enter the user logon name (UPN).";
        var at = u.IndexOf('@');
        if (at <= 0 || at != u.LastIndexOf('@') || at == u.Length - 1) return $"“{u}” is not a valid user logon name: it needs one @ with a name before it and a domain after it.";
        var prefix = u[..at];
        if (prefix.Length > MaxUpnPrefix) return $"The part of the logon name before the @ is {prefix.Length} characters; the limit is {MaxUpnPrefix}.";
        var bad = prefix.Where(c => !(c < 128 && char.IsLetterOrDigit(c)) && UpnPrefixExtra.IndexOf(c) < 0).Distinct().ToList();
        if (bad.Count > 0)
            return $"The logon name can't contain {string.Join(" ", bad.Select(c => char.IsWhiteSpace(c) ? "spaces" : c.ToString()))} before the @.";
        if (prefix.StartsWith('.') || prefix.EndsWith('.') || prefix.Contains("..")) return "The logon name can't start or end with a period, or have two in a row.";
        if (!u[(at + 1)..].Contains('.')) return $"“{u}” has no domain after the @.";
        return null;
    }

    public static string UpnPrefix(string upn)
    {
        var at = (upn ?? string.Empty).IndexOf('@');
        return at < 0 ? upn ?? string.Empty : upn![..at];
    }

    /// <summary>
    /// The old local parts a rename replaces, each with what replaces it: the old primary address's, the old
    /// logon name and the old UPN's. The primary address comes first and wins a tie, so an alias made from the
    /// same old name as the primary follows the primary's new form.
    /// </summary>
    public static IReadOnlyDictionary<string, string> LocalPartMap(
        string? oldPrimary, string? newPrimary, string? oldSam, string? newSam, string? oldUpn, string? newUpn)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? from, string? to)
        {
            if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)) return;
            if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return;
            map.TryAdd(from.Trim(), to.Trim());
        }
        Add(oldPrimary is null ? null : GroupNaming.LocalPart(oldPrimary), newPrimary is null ? null : GroupNaming.LocalPart(newPrimary));
        Add(oldSam, newSam);
        Add(oldUpn is null ? null : UpnPrefix(oldUpn), newUpn is null ? null : UpnPrefix(newUpn));
        return map;
    }

    /// <summary>
    /// Suggests the new primary address when no naming template gives one: if the old address was the old logon
    /// name or the old UPN's prefix at some domain, the new one is the new name at the same domain. Null otherwise,
    /// because a guess the operator has to spot and undo is worse than an empty box.
    /// </summary>
    public static string? SuggestAddress(string? oldPrimary, string oldSam, string newSam, string oldUpn, string newUpn)
    {
        if (string.IsNullOrWhiteSpace(oldPrimary)) return null;
        var local = GroupNaming.LocalPart(oldPrimary);
        var domain = GroupNaming.Domain(oldPrimary);
        if (domain.Length == 0) return null;
        if (!string.IsNullOrWhiteSpace(newSam) && string.Equals(local, oldSam, StringComparison.OrdinalIgnoreCase))
            return $"{newSam.Trim()}@{domain}";
        var newPrefix = UpnPrefix(newUpn);
        if (!string.IsNullOrWhiteSpace(newPrefix) && string.Equals(local, UpnPrefix(oldUpn), StringComparison.OrdinalIgnoreCase))
            return $"{newPrefix.Trim()}@{domain}";
        return null;
    }

    /// <summary>The plan for a user's addresses: the new list, and the old addresses it no longer holds.</summary>
    public sealed record AddressPlan(IReadOnlyList<string> Addresses, IReadOnlyList<string> Added, IReadOnlyList<string> Removed);

    /// <summary>
    /// Plans a user's proxyAddresses for a new primary. The new primary goes first as <c>SMTP:</c>. Every SMTP
    /// address whose local part is an old name in <paramref name="localMap"/> gets a counterpart with the new name
    /// at the same domain, and is then kept as a lowercase <c>smtp:</c> alias or dropped, as
    /// <paramref name="keepOld"/> says. Any other entry (X500, SIP, the tenant routing address, unrelated aliases)
    /// stays, demoted to <c>smtp:</c> if it was the primary. Nothing is listed twice.
    /// </summary>
    /// <param name="oldPrimary">The primary now; added as an alias when the list held no proxies, only <c>mail</c>.</param>
    public static AddressPlan PlanProxyAddresses(
        IReadOnlyList<string> current, string? oldPrimary, string newPrimary,
        IReadOnlyDictionary<string, string> localMap, bool keepOld)
    {
        var primary = newPrimary.Trim();
        var result = new List<string>();
        var added = new List<string>();
        var removed = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var had = new HashSet<string>(current.Where(IsSmtp).Select(a => a[5..].Trim()), StringComparer.OrdinalIgnoreCase);

        void AddSmtp(string prefix, string address)
        {
            if (!seen.Add(address)) return;
            result.Add(prefix + address);
            if (!had.Contains(address)) added.Add(address);
        }

        AddSmtp("SMTP:", primary);

        var smtpEntries = current.Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
        // A user with mail but no proxies: Entra takes mail as the primary, so it is the old address to carry.
        if (!string.IsNullOrWhiteSpace(oldPrimary) && !smtpEntries.Where(IsSmtp).Any())
        {
            smtpEntries.Add("SMTP:" + oldPrimary.Trim());
            had.Add(oldPrimary.Trim());
        }

        foreach (var entry in smtpEntries)
        {
            if (!IsSmtp(entry))
            {
                if (seen.Add(entry.Trim())) result.Add(entry.Trim());
                continue;
            }
            var address = entry[5..].Trim();
            if (address.Length == 0 || string.Equals(address, primary, StringComparison.OrdinalIgnoreCase)) continue;

            var local = GroupNaming.LocalPart(address);
            var domain = GroupNaming.Domain(address);
            if (domain.Length > 0 && localMap.TryGetValue(local, out var newLocal))
            {
                AddSmtp("smtp:", $"{newLocal}@{domain}");
                if (keepOld) AddSmtp("smtp:", address);
                else if (!seen.Contains(address)) removed.Add(address);
                continue;
            }
            // The old primary is replaced even when its local part is not an old name (a change of domain only).
            if (!keepOld && !string.IsNullOrWhiteSpace(oldPrimary)
                && string.Equals(address, oldPrimary.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                removed.Add(address);
                continue;
            }
            AddSmtp("smtp:", address);
        }
        return new AddressPlan(result, added, removed);
    }

    /// <summary>True for an SMTP proxy, primary or not.</summary>
    public static bool IsSmtp(string entry) =>
        entry.Trim().StartsWith("smtp:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The paths that still name the old logon name after a rename: AD renames neither the folder nor the profile,
    /// so whoever manages them has to.
    /// </summary>
    public static IReadOnlyList<string> PathsNamingOldLogon(string oldSam, params (string What, string? Path)[] paths)
    {
        if (string.IsNullOrWhiteSpace(oldSam)) return Array.Empty<string>();
        return paths
            .Where(p => !string.IsNullOrWhiteSpace(p.Path)
                        && p.Path!.Split('\\', '/').Any(seg => string.Equals(seg, oldSam, StringComparison.OrdinalIgnoreCase)
                                                             || seg.StartsWith(oldSam + ".", StringComparison.OrdinalIgnoreCase)))
            .Select(p => $"{p.What}: {p.Path}")
            .ToList();
    }
}
