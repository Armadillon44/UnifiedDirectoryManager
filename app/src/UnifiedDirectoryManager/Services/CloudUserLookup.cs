namespace UnifiedDirectoryManager.Services;

/// <summary>
/// How to address the cloud copy of an on-prem user: found by SID first, then by UPN.
/// </summary>
/// <remarks>
/// The UPN is the obvious key and the wrong first one. Renaming a user's logon name changes the on-prem UPN at
/// once, but Microsoft 365 keeps the old one until the next Entra Connect sync, so a UPN lookup reports the user as
/// "not in Entra" for that whole window, and the Exchange tab cannot find the mailbox. The SID never changes.
/// </remarks>
public static class CloudUserLookup
{
    /// <summary>The key to use: the cloud user's object ID and current UPN when found by SID; otherwise the on-prem UPN.</summary>
    /// <param name="Id">Null when the user was not found by SID.</param>
    public readonly record struct Key(string? Id, string? Upn)
    {
        /// <summary>What Graph addresses the user by: the object ID when known, else the UPN.</summary>
        public string? ForGraph => Id ?? Upn;
    }

    /// <summary>
    /// Looks the user up by SID and returns how to address it. With no SID, or no cloud user with that SID, the
    /// on-prem UPN comes back unchanged and costs nothing more. Throws when the lookup FAILED: "not synced" and
    /// "Graph is throttling" need different words, and the callers say which.
    /// </summary>
    public static async Task<Key> ResolveAsync(IGraphService graph, string? onPremSid, string? upn,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(onPremSid) && onPremSid.StartsWith("S-", StringComparison.OrdinalIgnoreCase)
            && await graph.GetUserNamingByOnPremSidAsync(onPremSid, cancellationToken) is { } bySid)
            return new Key(bySid.Id, string.IsNullOrWhiteSpace(bySid.UserPrincipalName) ? upn : bySid.UserPrincipalName);
        return new Key(null, upn);
    }
}
