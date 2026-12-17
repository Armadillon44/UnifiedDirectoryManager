namespace UnifiedDirectoryManager.Models;

/// <summary>
/// Where the operator opened the user from, which says how to find it. Every user is renamed in on-prem AD: in
/// this tenant all of a synced user's names are mastered there, and cloud-only users are out of scope.
/// </summary>
public enum UserRenameOrigin
{
    /// <summary><see cref="UserRenameSource.Identity"/> is an on-prem distinguished name.</summary>
    OnPremDn,
    /// <summary>
    /// <see cref="UserRenameSource.Identity"/> is anything Graph resolves a user by: its object ID or its UPN. Used for
    /// the Entra user list and for a mailbox in the Exchange list; the user is followed to AD by its SID.
    /// </summary>
    CloudUser,
}

/// <summary>A user to rename, as the place it was opened from knows it.</summary>
public sealed record UserRenameSource(UserRenameOrigin Origin, string Identity, string? DisplayHint = null);

/// <summary>
/// A user as read immediately before renaming it. The renamer compares the request against this, so anything not
/// read here cannot be changed, and the checks that need the old values (an address made from the old logon
/// name, a home folder named after it) have them.
/// </summary>
public sealed record UserRenameSubject
{
    /// <summary>The user's DN now.</summary>
    public required string Dn { get; init; }

    /// <summary>The objectGUID: what a template stores its default manager by.</summary>
    public string? ObjectGuid { get; init; }

    /// <summary>The SID: how the user's cloud copy is found, and told apart from other holders of its addresses.</summary>
    public string? Sid { get; init; }

    /// <summary>The full name: <c>cn</c>, the name in the tree.</summary>
    public required string Name { get; init; }

    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;

    /// <summary>Not renamed here, but a naming template's patterns may use them ({middle}, {initials}).</summary>
    public string MiddleName { get; init; } = string.Empty;
    public string Initials { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;
    public string SamAccountName { get; init; } = string.Empty;
    public string Upn { get; init; } = string.Empty;

    /// <summary>The <c>mail</c> attribute.</summary>
    public string? Mail { get; init; }

    /// <summary>The primary SMTP address: the <c>SMTP:</c> proxy, or <c>mail</c> when there are no proxies.</summary>
    public string? PrimaryAddress { get; init; }

    /// <summary>Every proxy address with its type prefix (SMTP:, smtp:, X500:, …), as stored.</summary>
    public IReadOnlyList<string> Addresses { get; init; } = Array.Empty<string>();

    /// <summary><c>mailNickname</c>, when set. It is updated only when it was the old logon name.</summary>
    public string? MailNickname { get; init; }

    /// <summary>Home folder, profile and logon script paths: AD does not rename a folder named after the logon name.</summary>
    public string? HomeDirectory { get; init; }
    public string? ProfilePath { get; init; }
    public string? ScriptPath { get; init; }

    /// <summary>True when the account has a servicePrincipalName: something runs as it, and its logon name matters.</summary>
    public bool HasServicePrincipalName { get; init; }

    /// <summary>True when the user was opened from a cloud list and followed to AD by its SID.</summary>
    public bool RedirectedFromCloud { get; init; }

    public bool HasAddress => !string.IsNullOrWhiteSpace(PrimaryAddress);
}

/// <summary>What the operator asked for.</summary>
/// <param name="ChangeLogon">
/// True changes the pre-Windows 2000 logon name and the UPN as well as the names (first, last, full and display
/// name), which change on their own without the user noticing.
/// </param>
/// <param name="NewPrimaryAddress">
/// The new primary address; null or unchanged leaves the addresses alone. Independent of
/// <paramref name="ChangeLogon"/>: the address can change without the logon names, and they without it.
/// </param>
/// <param name="KeepOldAddresses">True keeps each replaced address as a secondary (an alias), so mail sent to it still arrives.</param>
public sealed record UserRenameRequest(
    string FirstName, string LastName, string Name, string DisplayName,
    bool ChangeLogon, string? SamAccountName, string? Upn, string? NewPrimaryAddress, bool KeepOldAddresses);

/// <summary>What a rename did, read back from AD rather than assumed from the request.</summary>
/// <param name="Succeeded">True when everything asked for was written.</param>
/// <param name="Dn">The user's DN now: the new one, or the old one when the name in the tree did not change.</param>
/// <param name="NamePending">The attributes were written but the name in the tree was not; only that is left to retry.</param>
public sealed record UserRenameOutcome(
    bool Succeeded, string Dn, string ActualName, string ActualDisplayName, string ActualSamAccountName,
    string ActualUpn, string? ActualPrimaryAddress, IReadOnlyList<string> Notes, string? Error, bool NamePending);

/// <summary>A cloud user's names, as Microsoft Graph reports them.</summary>
public sealed record CloudUserNaming(
    string Id, string DisplayName, string? UserPrincipalName, string? Mail, IReadOnlyList<string> ProxyAddresses,
    bool IsSynced, string? OnPremSid);
