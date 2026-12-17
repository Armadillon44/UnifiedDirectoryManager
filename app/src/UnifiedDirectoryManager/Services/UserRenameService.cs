using UnifiedDirectoryManager.Models;

namespace UnifiedDirectoryManager.Services;

/// <summary>
/// Renames an on-prem AD user: its names always, and its logon names and email address when asked. See
/// docs/rename-plan.md.
/// </summary>
/// <remarks>
/// <para>
/// Every user is renamed in AD, wherever it was opened. In this tenant a synced user's names and addresses are all
/// mastered on-prem (no hybrid Exchange), so Entra and Exchange refuse to change them; a user opened from a cloud
/// list is followed to its AD account by its SID. Cloud-only users are out of scope.
/// </para>
/// <para>
/// The write is the one the group renamer makes: every attribute in ONE LDAP modify, which the DC applies as a
/// single operation and inside which it enforces the uniqueness of the UPN and the pre-Windows 2000 name, so a
/// refusal changes nothing; then the modify-DN for the name in the tree; then a read-back, so what the operator is
/// shown is what AD holds.
/// </para>
/// </remarks>
public sealed class UserRenameService
{
    private readonly IDirectoryService _directory;
    private readonly IGraphService _graph;
    private readonly IExchangeService _exchange;
    private readonly ReferenceMaintenance? _references;

    public UserRenameService(IDirectoryService directory, IGraphService graph, IExchangeService exchange,
        ReferenceMaintenance? references)
    {
        _directory = directory;
        _graph = graph;
        _exchange = exchange;
        _references = references;
    }

    /// <summary>AD's upper bound on <c>givenName</c> and <c>sn</c>.</summary>
    public const int MaxGivenOrSurname = 64;

    // --- Finding the user -------------------------------------------------------------------------------------

    /// <summary>Reads the user named by <paramref name="source"/>, following a cloud user to its AD account.</summary>
    /// <exception cref="InvalidOperationException">With a message for the operator, when it cannot be renamed from here.</exception>
    public Task<UserRenameSubject> LoadAsync(UserRenameSource source, CancellationToken cancellationToken = default) =>
        source.Origin == UserRenameOrigin.OnPremDn
            ? LoadOnPremAsync(source.Identity, redirected: false, cancellationToken)
            : LoadFromCloudAsync(source, cancellationToken);

    private async Task<UserRenameSubject> LoadFromCloudAsync(UserRenameSource source, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(source.DisplayHint) ? source.Identity : source.DisplayHint!;
        if (!_graph.IsSignedIn) throw new InvalidOperationException("Sign in to Entra ID to rename this user.");
        var u = await _graph.GetUserNamingAsync(source.Identity, ct)
                ?? throw new InvalidOperationException($"Entra ID has no user “{name}” any more.");
        if (!u.IsSynced)
            throw new InvalidOperationException(
                $"“{u.DisplayName}” exists only in Microsoft 365. This app renames users in Active Directory; rename this one in the Microsoft 365 admin center.");
        if (string.IsNullOrWhiteSpace(u.OnPremSid))
            throw new InvalidOperationException(
                $"“{u.DisplayName}” is synchronized from Active Directory, but its on-premises account could not be identified from here. Rename it from the Active Directory tree.");
        if (!_directory.IsConnected)
            throw new InvalidOperationException($"“{u.DisplayName}” is synchronized from Active Directory, so it is renamed there. Connect to Active Directory first.");
        var dn = await _directory.FindDnBySidAsync(u.OnPremSid, ct)
                 ?? throw new InvalidOperationException($"“{u.DisplayName}” is synchronized from Active Directory, but no account with its SID was found in the connected domain.");
        return await LoadOnPremAsync(dn, redirected: true, ct);
    }

    private async Task<UserRenameSubject> LoadOnPremAsync(string dn, bool redirected, CancellationToken ct)
    {
        if (!_directory.IsConnected) throw new InvalidOperationException("Connect to Active Directory to rename this user.");
        var attrs = await _directory.LoadObjectAsync(dn, ct);
        if (attrs.Count == 0) throw new InvalidOperationException("The user could not be read. It may have been deleted or moved.");

        AdAttribute? A(string ldap) => attrs.FirstOrDefault(a => a.LdapName.Equals(ldap, StringComparison.OrdinalIgnoreCase));
        string? Raw(string ldap) => A(ldap)?.RawValues.FirstOrDefault(v => !string.IsNullOrEmpty(v));
        string? Shown(string ldap) => A(ldap)?.DisplayValues.FirstOrDefault(v => !string.IsNullOrEmpty(v));

        // A computer is a user to the schema; it is renamed on the machine, never here.
        var classes = A("objectClass")?.RawValues.ToList() ?? new List<string>();
        if (classes.Count > 0 && (!classes.Any(c => c.Equals("user", StringComparison.OrdinalIgnoreCase))
                                  || classes.Any(c => c.Equals("computer", StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("Only user accounts can be renamed here.");

        var proxies = A("proxyAddresses")?.RawValues.Where(v => !string.IsNullOrWhiteSpace(v)).ToList() ?? new List<string>();
        var mail = Raw("mail");
        return new UserRenameSubject
        {
            Dn = dn,
            ObjectGuid = Shown("objectGUID") ?? await _directory.GetObjectGuidAsync(dn, ct),
            Sid = Shown("objectSid"),
            Name = Raw("cn") ?? Raw("name") ?? NameResolver.RdnFallback(dn),
            FirstName = Raw("givenName") ?? string.Empty,
            LastName = Raw("sn") ?? string.Empty,
            MiddleName = Raw("middleName") ?? string.Empty,
            Initials = Raw("initials") ?? string.Empty,
            DisplayName = Raw("displayName") ?? string.Empty,
            SamAccountName = Raw("sAMAccountName") ?? string.Empty,
            Upn = Raw("userPrincipalName") ?? string.Empty,
            Mail = mail,
            PrimaryAddress = GroupNaming.PrimaryOf(proxies) ?? mail,
            Addresses = proxies,
            MailNickname = Raw("mailNickname"),
            HomeDirectory = Raw("homeDirectory"),
            ProfilePath = Raw("profilePath"),
            ScriptPath = Raw("scriptPath"),
            HasServicePrincipalName = A("servicePrincipalName")?.RawValues.Any(v => !string.IsNullOrWhiteSpace(v)) == true,
            RedirectedFromCloud = redirected,
        };
    }

    // --- What the request changes -----------------------------------------------------------------------------

    /// <summary>Everything a request resolves to, worked out once so the check, the confirmation and the write agree.</summary>
    private sealed record Plan(
        string FirstName, string LastName, string Name, string DisplayName,
        string? Sam, string? Upn, string? Primary, UserNaming.AddressPlan? Addresses, string? MailNickname);

    private static Plan MakePlan(UserRenameSubject s, UserRenameRequest r)
    {
        var first = (r.FirstName ?? string.Empty).Trim();
        var last = (r.LastName ?? string.Empty).Trim();
        var name = (r.Name ?? string.Empty).Trim();
        var display = (r.DisplayName ?? string.Empty).Trim();
        // The logon names change only when asked; the address is asked for separately, so either can change alone.
        string? sam = r.ChangeLogon ? (r.SamAccountName ?? string.Empty).Trim() : null;
        string? upn = r.ChangeLogon ? (r.Upn ?? string.Empty).Trim() : null;
        string? primary = (r.NewPrimaryAddress ?? string.Empty).Trim();
        if (primary.Length == 0 || !s.HasAddress
            || string.Equals(primary, s.PrimaryAddress, StringComparison.Ordinal)) primary = null;

        UserNaming.AddressPlan? addresses = null;
        if (primary is not null && GroupNaming.AddressProblem(primary) is null)
        {
            // A name that is not changing maps to itself, so with the logon name kept only the aliases made from
            // the old address get a new-name twin.
            var map = UserNaming.LocalPartMap(s.PrimaryAddress, primary, s.SamAccountName, sam ?? s.SamAccountName, s.Upn, upn ?? s.Upn);
            addresses = UserNaming.PlanProxyAddresses(s.Addresses, s.PrimaryAddress, primary, map, r.KeepOldAddresses);
        }

        // mailNickname is the cloud alias. Only one that was the old logon name or address follows the rename.
        string? nickname = null;
        if (!string.IsNullOrWhiteSpace(s.MailNickname))
        {
            var samChanges = !string.IsNullOrEmpty(sam) && !string.Equals(sam, s.SamAccountName, StringComparison.OrdinalIgnoreCase);
            if (samChanges && string.Equals(s.MailNickname, s.SamAccountName, StringComparison.OrdinalIgnoreCase)) nickname = sam;
            else if (primary is not null && s.PrimaryAddress is { } old
                     && string.Equals(s.MailNickname, GroupNaming.LocalPart(old), StringComparison.OrdinalIgnoreCase))
                nickname = GroupNaming.LocalPart(primary);
            if (nickname is not null && string.Equals(nickname, s.MailNickname, StringComparison.Ordinal)) nickname = null;
        }
        return new Plan(first, last, name, display, sam, upn, primary, addresses, nickname);
    }

    // --- Checking before writing ------------------------------------------------------------------------------

    /// <summary>
    /// Checks a request against the user and everything else that could hold the names and addresses it asks for.
    /// Never writes. A check that cannot run becomes a warning rather than a pass that looks like a result.
    /// </summary>
    public async Task<RenameCheck> CheckAsync(UserRenameSubject s, UserRenameRequest r, CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        var problems = new List<string>();
        var warnings = new List<string>();
        var changes = new List<RenameChange>();
        var p = MakePlan(s, r);

        // Names.
        Compare("First name", s.FirstName, p.FirstName, MaxGivenOrSurname, "first name");
        Compare("Last name", s.LastName, p.LastName, MaxGivenOrSurname, "last name");
        if (GroupNaming.NameProblem(p.Name, "full name", GroupNaming.MaxCommonName) is { } np) problems.Add(np);
        else if (!string.Equals(p.Name, s.Name, StringComparison.Ordinal))
        {
            changes.Add(new("Full name", s.Name, p.Name));
            var newDn = DirectoryService.BuildRenamedDn(s.Dn, p.Name);
            // Only another object in the same OU can clash; the user with its case changed cannot.
            if (!string.Equals(newDn, s.Dn, StringComparison.OrdinalIgnoreCase)
                && await Try(() => _directory.ExistsAsync(newDn, ct), warnings, "whether the full name is free in its OU") == true)
                problems.Add($"Another object in this OU is already called “{p.Name}”.");
        }
        if (p.DisplayName.Length > GroupNaming.MaxDisplayName)
            problems.Add($"The display name is {p.DisplayName.Length} characters; the limit is {GroupNaming.MaxDisplayName}.");
        else if (p.DisplayName.Length == 0 && s.DisplayName.Length > 0)
            problems.Add("Enter a display name: it is what the address book, Teams and Entra ID show.");
        else if (!string.Equals(p.DisplayName, s.DisplayName, StringComparison.Ordinal))
            changes.Add(new("Display name", Blank(s.DisplayName), Blank(p.DisplayName)));

        // The cloud copy, found by SID: it says whether the user is synced, and which cloud objects are the user itself.
        var addressAsked = !string.IsNullOrWhiteSpace(r.NewPrimaryAddress);
        CloudUserNaming? cloudSelf = null;
        if ((r.ChangeLogon || addressAsked) && _graph.IsSignedIn && !string.IsNullOrWhiteSpace(s.Sid))
            cloudSelf = await Try(() => _graph.GetUserNamingByOnPremSidAsync(s.Sid!, ct), warnings, "where the user is in Microsoft 365");

        if (r.ChangeLogon) await CheckLogonAsync(s, p, cloudSelf, problems, warnings, changes, ct);
        if (addressAsked) await CheckAddressesAsync(s, p, r, cloudSelf, problems, warnings, changes, ct);
        if (p.MailNickname is not null)
            changes.Add(new("Email alias (mailNickname)", s.MailNickname ?? string.Empty, p.MailNickname));

        // The address changing while the sign-in name stays: worth saying only when the two matched until now.
        if (!r.ChangeLogon && p.Primary is not null && string.Equals(s.Upn, s.PrimaryAddress, StringComparison.OrdinalIgnoreCase))
            warnings.Add($"{s.Upn} stays the user's sign-in name while the email address becomes {p.Primary}. Microsoft recommends the two match, so the user knows which to type. Tick “Change the logon name” as well if they should.");

        if (changes.Count > 0)
            warnings.Add(s.RedirectedFromCloud || cloudSelf is not null
                ? "Entra ID, Teams and Exchange Online show the new names after the next Entra Connect sync."
                : "If this user is synced to Microsoft 365, Entra ID, Teams and Exchange Online show the new names after the next Entra Connect sync.");
        return new RenameCheck(problems, warnings, changes);

        void Compare(string what, string before, string after, int max, string noun)
        {
            if (after.Length > max) problems.Add($"The {noun} is {after.Length} characters; the limit is {max}.");
            else if (after.Any(char.IsControl)) problems.Add($"The {noun} can't contain control characters.");
            else if (!string.Equals(after, before, StringComparison.Ordinal)) changes.Add(new(what, Blank(before), Blank(after)));
        }
    }

    private async Task CheckLogonAsync(UserRenameSubject s, Plan p, CloudUserNaming? cloudSelf,
        List<string> problems, List<string> warnings, List<RenameChange> changes, CancellationToken ct)
    {
        var sam = p.Sam ?? string.Empty;
        var samChanged = false;
        if (UserNaming.SamProblem(sam) is { } sp) problems.Add(sp);
        else if (!string.Equals(sam, s.SamAccountName, StringComparison.Ordinal))
        {
            samChanged = true;
            changes.Add(new("Pre-Windows 2000 logon name", Blank(s.SamAccountName), sam));
            // A change of case alone is the same name to AD, so it cannot clash with anything.
            if (!string.Equals(sam, s.SamAccountName, StringComparison.OrdinalIgnoreCase))
            {
                var taken = await Try(() => _directory.FindExistingSamAccountNamesAsync(new[] { sam }, ct), warnings,
                                      "whether the pre-Windows 2000 logon name is free");
                if (taken?.Contains(sam) == true)
                    problems.Add($"The pre-Windows 2000 logon name “{sam}” is already used by another account in the domain.");
            }
        }

        var upn = p.Upn ?? string.Empty;
        var upnChanged = false;
        if (UserNaming.UpnProblem(upn) is { } up) problems.Add(up);
        else if (!string.Equals(upn, s.Upn, StringComparison.Ordinal))
        {
            upnChanged = true;
            changes.Add(new("User logon name (UPN)", Blank(s.Upn), upn));
            if (!string.Equals(upn, s.Upn, StringComparison.OrdinalIgnoreCase))
            {
                var owners = await Try(() => _directory.FindUpnOwnersAsync(upn, ct), warnings, "whether the logon name is free in Active Directory");
                var other = owners?.FirstOrDefault(dn => !string.Equals(dn, s.Dn, StringComparison.OrdinalIgnoreCase));
                if (other is not null) problems.Add($"{upn} is already the logon name of {NameResolver.RdnFallback(other)} in Active Directory.");
                else if (_graph.IsSignedIn)
                {
                    // A cloud-only account the DCs never see: sync would quarantine the UPN and give the user a placeholder.
                    var cloudOwner = await Try(() => _graph.GetUserNamingAsync(upn, ct), warnings, "whether the logon name is free in Microsoft 365");
                    if (cloudOwner is not null && !string.Equals(cloudOwner.Id, cloudSelf?.Id, StringComparison.OrdinalIgnoreCase))
                        problems.Add($"{upn} is already the logon name of “{cloudOwner.DisplayName}” in Microsoft 365.");
                }
            }

            // A synced user's UPN keeps its suffix in Microsoft 365 only if the tenant has verified that domain.
            var suffix = GroupNaming.Domain(upn);
            if (cloudSelf is not null && !string.Equals(suffix, GroupNaming.Domain(s.Upn), StringComparison.OrdinalIgnoreCase))
            {
                var verified = await Try(() => _graph.GetVerifiedDomainsAsync(ct), warnings, "the tenant's verified domains");
                if (verified is not null && !verified.Contains(suffix, StringComparer.OrdinalIgnoreCase))
                    problems.Add($"“{suffix}” is not a verified domain in Microsoft 365. Entra Connect would give the user an @…onmicrosoft.com logon name instead.");
            }
        }
        if (!_graph.IsSignedIn && upnChanged)
            warnings.Add("Microsoft 365 was not checked for the new logon name, because nobody is signed in to Entra ID.");

        if (samChanged || upnChanged)
        {
            warnings.Add("Changing the logon name affects the user: their OneDrive address changes (old links to it stop working), "
                         + "Office and Teams need them to sign out and back in, the Authenticator app may show a second account, "
                         + "and anything that uses the old name (saved passwords, scripts, services) needs the new one. "
                         + "Microsoft suggests doing it outside working hours.");
            if (upnChanged && cloudSelf is not null)
                warnings.Add("If the logon name does not change in Microsoft 365 after the sync, Entra Connect may not be set to sync logon-name changes for licensed users (SynchronizeUpnForManagedUsers).");
        }
        if (samChanged)
        {
            foreach (var path in UserNaming.PathsNamingOldLogon(s.SamAccountName,
                         ("Home folder", s.HomeDirectory), ("Profile path", s.ProfilePath), ("Logon script", s.ScriptPath)))
                warnings.Add($"{path} still uses the old logon name. AD does not rename folders; move it and update the path if it should follow.");
            if (s.HasServicePrincipalName)
                warnings.Add("This account has a service principal name, so a service probably runs as it. Anything that signs in as the old logon name will stop working.");
        }
    }

    private async Task CheckAddressesAsync(UserRenameSubject s, Plan p, UserRenameRequest r, CloudUserNaming? cloudSelf,
        List<string> problems, List<string> warnings, List<RenameChange> changes, CancellationToken ct)
    {
        if (!s.HasAddress && !string.IsNullOrWhiteSpace(r.NewPrimaryAddress))
        {
            problems.Add("This user has no email address to change.");
            return;
        }
        if (p.Primary is null) return;
        if (GroupNaming.AddressProblem(p.Primary) is { } ap) { problems.Add(ap); return; }
        var plan = p.Addresses!;

        changes.Add(new("Primary email address", s.PrimaryAddress ?? string.Empty, p.Primary));
        foreach (var a in plan.Added.Where(a => !string.Equals(a, p.Primary, StringComparison.OrdinalIgnoreCase)))
            changes.Add(new("New alias", string.Empty, a));
        if (r.KeepOldAddresses && s.PrimaryAddress is { } old && GroupNaming.Holds(plan.Addresses, old))
            changes.Add(new("Old address", old, "kept as an alias, so mail sent to it still arrives"));
        foreach (var gone in plan.Removed)
        {
            changes.Add(new("Removed address", gone, "(removed)"));
            warnings.Add($"{gone} is removed, so mail sent to it will be rejected. Keep it as an alias if anyone still uses it.");
        }

        var oldDomain = GroupNaming.Domain(s.PrimaryAddress ?? string.Empty);
        var newDomain = GroupNaming.Domain(p.Primary);
        if (!string.Equals(newDomain, oldDomain, StringComparison.OrdinalIgnoreCase)
            && !s.Addresses.Any(a => UserNaming.IsSmtp(a) && string.Equals(GroupNaming.Domain(a.Trim()[5..]), newDomain, StringComparison.OrdinalIgnoreCase)))
            warnings.Add($"“{newDomain}” is not a domain this user uses now. It must be a domain your organization accepts, or the address is refused.");

        // Only addresses the user does not hold yet can clash. Each is checked where it could be held.
        var self = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (cloudSelf is not null && cloudSelf.Id.Length > 0) self.Add(cloudSelf.Id);
        foreach (var address in plan.Added)
        {
            var owners = await Try(() => _directory.FindAddressOwnersAsync(address, ct), warnings, $"Active Directory for {address}");
            var other = owners?.FirstOrDefault(dn => !string.Equals(dn, s.Dn, StringComparison.OrdinalIgnoreCase));
            if (other is not null)
            {
                problems.Add($"{address} already belongs to {NameResolver.RdnFallback(other)} in Active Directory.");
                continue;
            }

            // The cloud holds objects AD never sees, and an address that clashes with one is quarantined by sync with
            // no error anyone is shown.
            if (_graph.IsSignedIn)
            {
                var cloud = await Try(() => _graph.FindAddressOwnersAsync(address, ct), warnings, $"Microsoft 365 for {address}");
                var cloudOther = cloud?.FirstOrDefault(o => !self.Contains(o.Id)
                    && !(s.Sid is not null && string.Equals(o.OnPremSid, s.Sid, StringComparison.OrdinalIgnoreCase)));
                if (cloudOther is not null)
                {
                    problems.Add($"{address} already belongs to {cloudOther.Kind.ToLowerInvariant()} “{cloudOther.DisplayName}” in Microsoft 365.");
                    continue;
                }
            }

            // Exchange sees every kind of recipient, mail contacts included, which Graph is not allowed to read here.
            if (_exchange.IsConnected)
            {
                var held = await Try(() => _exchange.FindRecipientConflictsAsync(null, address, ct), warnings, $"Exchange Online for {address}");
                var holder = held?.FirstOrDefault(c => c.Field == "Address" && !(c.EntraId is { } id && self.Contains(id)));
                if (holder is not null)
                    problems.Add($"{address} already belongs to {(string.IsNullOrWhiteSpace(holder.DisplayName) ? "another recipient" : $"“{holder.DisplayName}”")} in Exchange Online.");
            }
        }
        if (!_graph.IsSignedIn && plan.Added.Count > 0)
            warnings.Add("Microsoft 365 was not checked for the new addresses, because nobody is signed in to Entra ID.");
    }

    private static string Blank(string? s) => string.IsNullOrWhiteSpace(s) ? "(none)" : s;

    /// <summary>Runs a check, turning a failure into a warning that says what could not be checked.</summary>
    private static async Task<T?> Try<T>(Func<Task<T>> check, List<string> warnings, string what)
    {
        try { return await check(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            warnings.Add($"Could not check {what}: {Friendly(ex)}");
            return default;
        }
    }

    public static string Friendly(Exception ex) => GroupRenameService.Friendly(ex);

    // --- Writing ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Renames the user. Call <see cref="CheckAsync"/> first: this writes what it is given. Never throws for a
    /// refused write; the outcome says what was and was not done.
    /// </summary>
    public async Task<UserRenameOutcome> ApplyAsync(UserRenameSubject s, UserRenameRequest r, CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        var dn = s.Dn;
        var p = MakePlan(s, r);
        var notes = new List<string>();

        // Everything but the name in the tree goes in ONE modify: a refusal leaves the user exactly as it was.
        var writes = new List<PendingChange>();
        void SetOrClear(string ldap, string friendly, string before, string after)
        {
            if (string.Equals(before, after, StringComparison.Ordinal)) return;
            writes.Add(after.Length == 0
                ? new PendingChange { Op = ChangeOp.Clear, LdapName = ldap, FriendlyName = friendly }
                : new PendingChange { Op = ChangeOp.Set, LdapName = ldap, FriendlyName = friendly, Values = { after } });
        }
        SetOrClear("givenName", "First name", s.FirstName, p.FirstName);
        SetOrClear("sn", "Last name", s.LastName, p.LastName);
        SetOrClear("displayName", "Display name", s.DisplayName, p.DisplayName);
        if (r.ChangeLogon)
        {
            if (!string.IsNullOrEmpty(p.Sam)) SetOrClear("sAMAccountName", "Pre-Windows 2000 logon name", s.SamAccountName, p.Sam);
            if (!string.IsNullOrEmpty(p.Upn)) SetOrClear("userPrincipalName", "User logon name (UPN)", s.Upn, p.Upn);
        }
        // The address, with or without the logon names.
        if (p.Primary is not null && p.Addresses is not null)
        {
            writes.Add(new PendingChange { Op = ChangeOp.Set, LdapName = "mail", FriendlyName = "Email address", Values = { p.Primary } });
            writes.Add(new PendingChange
            {
                Op = ChangeOp.Set, LdapName = "proxyAddresses", FriendlyName = "Proxy addresses",
                Values = p.Addresses.Addresses.ToList(),
            });
        }
        if (p.MailNickname is not null) SetOrClear("mailNickname", "Email alias", s.MailNickname ?? string.Empty, p.MailNickname);

        if (writes.Count > 0)
        {
            try { await _directory.ApplyChangesAsync(dn, writes, ct); }
            catch (Exception ex)
            {
                return new UserRenameOutcome(false, dn, s.Name, s.DisplayName, s.SamAccountName, s.Upn, s.PrimaryAddress,
                    notes, "Nothing was changed: " + Friendly(ex), NamePending: false);
            }
        }

        // The name in the tree is a separate operation: AD changes cn only through a modify-DN.
        var newDn = dn;
        string? error = null;
        var namePending = false;
        if (!string.Equals(p.Name, s.Name, StringComparison.Ordinal))
        {
            try { newDn = await _directory.RenameObjectAsync(dn, p.Name, ct); }
            catch (Exception ex)
            {
                namePending = writes.Count > 0;
                error = (writes.Count > 0
                    ? "The other names were changed, but the user's full name in Active Directory was not: "
                    : "Nothing was changed: ") + Friendly(ex);
            }
        }

        // The addresses went in with the modify above, so they changed whatever the modify-DN did.
        var addressChanged = p.Primary is not null && p.Addresses is not null;
        if (addressChanged && s.PrimaryAddress is { } was)
            notes.Add(r.KeepOldAddresses
                ? $"{was} still delivers to this user: it was kept as an alias."
                : $"{was} was removed: mail sent to it will be rejected.");

        // Templates that have the user as their default manager, and scenarios that forward mail to them.
        if (_references is not null && s.ObjectGuid is { } guid
            && (!string.Equals(newDn, dn, StringComparison.Ordinal) || addressChanged || !string.Equals(p.DisplayName, s.DisplayName, StringComparison.Ordinal)))
        {
            // The user is already renamed: a file that cannot be saved is logged, never reported as a failed rename.
            try
            {
                var updated = await _references.RetargetUserAsync(guid, dn, newDn, s.PrimaryAddress,
                    addressChanged ? p.Primary : null, string.IsNullOrWhiteSpace(p.DisplayName) ? p.Name : p.DisplayName);
                if (updated > 0) notes.Add($"Updated {updated} template(s) or scenario(s) that use this user.");
            }
            catch (Exception ex) { AppLog.Instance.Warn($"Could not update templates and scenarios for {newDn}: {ex.Message}"); }
        }

        // Read back rather than echo the request: what AD holds is what the operator should see.
        UserRenameSubject? after = null;
        try { after = await LoadOnPremAsync(newDn, s.RedirectedFromCloud, ct); }
        catch (Exception ex) { notes.Add("The user could not be read back to confirm: " + Friendly(ex)); }

        AppLog.Instance.Info($"Renamed user {dn} -> {newDn}: "
            + $"full name “{s.Name}” → “{after?.Name ?? p.Name}”, display “{s.DisplayName}” → “{after?.DisplayName ?? p.DisplayName}”, "
            + $"first/last “{s.FirstName} {s.LastName}” → “{after?.FirstName ?? p.FirstName} {after?.LastName ?? p.LastName}”"
            + (r.ChangeLogon
                ? $", pre-Windows 2000 “{s.SamAccountName}” → “{after?.SamAccountName ?? p.Sam}”, UPN “{s.Upn}” → “{after?.Upn ?? p.Upn}”"
                : string.Empty)
            + (p.Primary is not null
                ? $", primary address {s.PrimaryAddress} → {after?.PrimaryAddress ?? p.Primary}, addresses [{string.Join(", ", s.Addresses)}] → [{string.Join(", ", after?.Addresses ?? p.Addresses?.Addresses ?? Array.Empty<string>())}]"
                : string.Empty)
            + (error is not null ? $". NOT FINISHED: {error}" : "."));

        return new UserRenameOutcome(error is null, newDn,
            after?.Name ?? (error is null ? p.Name : s.Name),
            after?.DisplayName ?? p.DisplayName,
            after?.SamAccountName ?? (r.ChangeLogon ? p.Sam ?? s.SamAccountName : s.SamAccountName),
            after?.Upn ?? (r.ChangeLogon ? p.Upn ?? s.Upn : s.Upn),
            after?.PrimaryAddress ?? p.Primary ?? s.PrimaryAddress,
            notes, error, namePending);
    }
}
