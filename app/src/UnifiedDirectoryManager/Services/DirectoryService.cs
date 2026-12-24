using System.DirectoryServices;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using UnifiedDirectoryManager.Models;
using Protocols = System.DirectoryServices.Protocols;

namespace UnifiedDirectoryManager.Services;

/// <summary>
/// Concrete AD access over System.DirectoryServices, with a lightweight LdapConnection probe for
/// connect/fail-over. Always binds with the explicitly-entered credentials (clients may be Entra-only).
/// </summary>
public sealed class DirectoryService : IDirectoryService
{
    private const int NormalAccount = 0x0200;
    private const int AccountDisable = 0x0002;

    // "Protected from accidental deletion" = a Deny ACE for Everyone (S-1-1-0) covering Delete and
    // DeleteTree on the object itself — the same ACE ADUC's checkbox and Set-ADObject add/remove.
    private const ActiveDirectoryRights DeleteRights =
        ActiveDirectoryRights.Delete | ActiveDirectoryRights.DeleteTree;
    private static readonly SecurityIdentifier EveryoneSid = new(WellKnownSidType.WorldSid, null);

    /// <summary>NT AUTHORITY\\SELF (S-1-5-10) — the user acting on their own object.</summary>
    /// <remarks>
    /// By SID, never by name. The account names behind these well-known SIDs are localised to the
    /// language of the first domain controller in the domain, so matching on “Everyone” or “SELF”
    /// silently finds nothing on a non-English domain.
    /// </remarks>
    private static readonly SecurityIdentifier SelfSid = new(WellKnownSidType.SelfSid, null);

    /// <summary>
    /// The Change Password control-access right, {AB721A53-1E2F-11D0-9819-00AA0040529B}.
    /// </summary>
    /// <remarks>
    /// Distinct from Reset Password ({00299570-246D-11D0-A768-00AA006E0529}): “change” requires the old
    /// password and is what the user does for themselves; “reset” is what an administrator does. Denying
    /// the wrong one of the two would take away an administrator's ability to reset the account.
    /// </remarks>
    private static readonly Guid ChangePasswordRight = new("AB721A53-1E2F-11D0-9819-00AA0040529B");

    /// <summary>userAccountControl DONT_EXPIRE_PASSWORD (0x10000).</summary>
    private const int DontExpirePassword = 0x10000;

    private ConnectionState? _current;
    private NameResolver? _resolver;

    public ConnectionState? Current => _current;
    public NameResolver? Resolver => _resolver;
    public bool IsConnected => _current is not null;

    private ConnectionState Required =>
        _current ?? throw new InvalidOperationException("Not connected to a domain controller.");

    // ---------------------------------------------------------------- Connect

    public async Task ConnectAsync(ConnectionProfile profile, string password, CancellationToken cancellationToken = default)
    {
        var candidates = profile.OrderedCandidates().ToList();
        if (candidates.Count == 0)
            throw new InvalidOperationException("Enter at least a primary domain controller hostname or IP.");

        // Bare usernames can't authenticate from a non-domain-joined (e.g. Entra-only) client — there
        // is no implicit domain to qualify them. Promote "user" to the UPN "user@domain"; pass
        // DOMAIN\user and existing UPNs through unchanged.
        var effectiveUser = NormalizeUsername(profile.Username, profile.DomainFqdn);
        AppLog.Instance.Info($"Connecting to domain '{profile.DomainFqdn}' as '{effectiveUser}' " +
                             $"({(profile.UseLdaps ? "LDAPS" : "LDAP+sign/seal")}); candidates: {string.Join(", ", candidates)}.");

        var errors = new List<string>();
        foreach (var host in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var nc = await Task.Run(() => ProbeAndReadNamingContext(host, profile, effectiveUser, password), cancellationToken);
                _current = new ConnectionState
                {
                    Server = host,
                    DomainFqdn = profile.DomainFqdn,
                    DefaultNamingContext = nc,
                    Username = effectiveUser,
                    Password = password,
                    UseLdaps = profile.UseLdaps,
                    IgnoreCertificateErrors = profile.IgnoreCertificateErrors,
                };
                _resolver = new NameResolver(_current);
                AppLog.Instance.Info($"Connected to DC '{host}' (naming context {nc}).");
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Instance.Warn($"Bind attempt to '{host}' failed: {Friendly(ex)}");
                errors.Add($"  • {host}: {Friendly(ex)}");
            }
        }

        AppLog.Instance.Error($"Connection to domain '{profile.DomainFqdn}' failed for all {candidates.Count} candidate DC(s).");
        throw new InvalidOperationException(
            "Could not connect to any domain controller with the supplied credentials:\n" + string.Join("\n", errors));
    }

    public void Disconnect()
    {
        _current = null;
        _resolver = null;
    }

    /// <summary>Promotes a bare username to a UPN using the domain; leaves DOMAIN\user and UPNs as-is.</summary>
    internal static string NormalizeUsername(string username, string domainFqdn)
    {
        var trimmed = (username ?? string.Empty).Trim();
        if (trimmed.Contains('\\') || trimmed.Contains('@')) return trimmed;
        return string.IsNullOrWhiteSpace(domainFqdn) ? trimmed : $"{trimmed}@{domainFqdn.Trim()}";
    }

    /// <summary>Binds to a single DC and returns its defaultNamingContext, or throws on failure.</summary>
    private static string ProbeAndReadNamingContext(string host, ConnectionProfile profile, string username, string password)
    {
        var port = profile.UseLdaps ? 636 : 389;
        var identifier = new Protocols.LdapDirectoryIdentifier(host, port);
        using var conn = new Protocols.LdapConnection(identifier, new NetworkCredential(username, password))
        {
            AuthType = Protocols.AuthType.Negotiate,
            Timeout = TimeSpan.FromSeconds(15),
        };
        conn.SessionOptions.ProtocolVersion = 3;
        if (profile.UseLdaps)
        {
            conn.SessionOptions.SecureSocketLayer = true;
            // Validate the server certificate by default; only bypass when the user opts in (insecure).
            if (profile.IgnoreCertificateErrors)
                conn.SessionOptions.VerifyServerCertificate = (_, _) => true;
        }
        else
        {
            conn.SessionOptions.Signing = true;
            conn.SessionOptions.Sealing = true;
        }

        conn.Bind();

        var request = new Protocols.SearchRequest(null, "(objectClass=*)", Protocols.SearchScope.Base, "defaultNamingContext");
        var response = (Protocols.SearchResponse)conn.SendRequest(request);
        if (response.Entries.Count == 0)
            throw new InvalidOperationException("Server did not return a RootDSE.");

        var values = response.Entries[0].Attributes["defaultNamingContext"]?.GetValues(typeof(string));
        if (values is null || values.Length == 0)
            throw new InvalidOperationException("Server did not expose defaultNamingContext.");
        return (string)values[0];
    }

    // ---------------------------------------------------------------- Tree

    public AdNode GetRootNode() => new()
    {
        DistinguishedName = Required.DefaultNamingContext,
        Name = string.IsNullOrWhiteSpace(Required.DomainFqdn) ? Required.DefaultNamingContext : Required.DomainFqdn,
        Type = AdObjectType.Domain,
        HasChildren = true,
    };

    public Task<IReadOnlyList<AdNode>> GetChildrenAsync(string distinguishedName, CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<AdNode>>(() =>
        {
            using var root = Required.CreateEntry(distinguishedName);
            using var searcher = new DirectorySearcher(root)
            {
                SearchScope = SearchScope.OneLevel,
                Filter = "(|(objectClass=organizationalUnit)(objectClass=container)(objectClass=builtinDomain))",
                PageSize = 500,
            };
            searcher.PropertiesToLoad.AddRange(new[] { "name", "distinguishedName", "objectClass" });
            searcher.Sort = new SortOption("name", SortDirection.Ascending);

            var nodes = new List<AdNode>();
            using var results = searcher.FindAll();
            foreach (SearchResult r in results)
            {
                var dn = GetString(r, "distinguishedName");
                if (string.IsNullOrEmpty(dn)) continue;
                nodes.Add(new AdNode
                {
                    DistinguishedName = dn,
                    Name = GetString(r, "name"),
                    Type = AdObjectTypeExtensions.FromClasses(GetStrings(r, "objectClass")),
                    HasChildren = true,
                });
            }
            return nodes;
        }, cancellationToken);
    }

    // ---------------------------------------------------------------- List / search

    public Task<IReadOnlyList<AdObjectRow>> ListObjectsAsync(
        string baseDn, AdObjectType filter, IReadOnlyList<string> columns, bool subtree,
        CancellationToken cancellationToken = default)
    {
        var query = new SearchQuery
        {
            ObjectType = filter,
            BaseDn = baseDn,
            Scope = subtree ? SearchScope.Subtree : SearchScope.OneLevel,
        };
        return SearchAsync(query, columns, cancellationToken);
    }

    public Task<IReadOnlyList<AdObjectRow>> SearchAsync(
        SearchQuery query, IReadOnlyList<string> columns, CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<AdObjectRow>>(() =>
        {
            // Search each selected base DN under the same filter/scope and merge the results. An object
            // can fall under more than one selected base (e.g. a parent OU plus one of its children with
            // subtree scope), so dedupe by DN while preserving first-seen order.
            var bases = query.EffectiveBaseDns();
            if (bases.Count == 0) bases = new[] { Required.DefaultNamingContext };

            var filter = query.BuildFilter();
            var props = RequiredProps(columns).ToArray();

            var rows = new List<AdObjectRow>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var b in bases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var baseDn = string.IsNullOrWhiteSpace(b) ? Required.DefaultNamingContext : b;
                using var root = Required.CreateEntry(baseDn);
                using var searcher = new DirectorySearcher(root)
                {
                    SearchScope = query.Scope,
                    Filter = filter,
                    PageSize = 1000,
                    // Read only the DACL of the security descriptor (avoids needing SACL/SeSecurity privilege)
                    // so each row can report whether it's protected from accidental deletion.
                    SecurityMasks = SecurityMasks.Dacl,
                };

                foreach (var prop in props)
                    searcher.PropertiesToLoad.Add(prop);
                searcher.PropertiesToLoad.Add("ntSecurityDescriptor");

                using var results = searcher.FindAll();
                foreach (SearchResult r in results)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var dn = GetString(r, "distinguishedName");
                    if (string.IsNullOrEmpty(dn) || !seen.Add(dn)) continue;

                    var row = new AdObjectRow
                    {
                        DistinguishedName = dn,
                        Name = GetString(r, "name"),
                        Type = AdObjectTypeExtensions.FromClasses(GetStrings(r, "objectClass")),
                    };
                    if (r.Properties.Contains("userAccountControl") && r.Properties["userAccountControl"].Count > 0
                        && r.Properties["userAccountControl"][0] is int uac)
                        row.IsDisabled = AdValueFormatter.IsAccountDisabled(uac);
                    row.IsProtected = ReadDeleteProtection(r);
                    foreach (var col in columns)
                        row.Values[col] = ProjectColumn(r, col);
                    rows.Add(row);
                }
            }
            return rows;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<AdObjectRow>> SearchByNameAsync(string text, AdObjectType type, CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<AdObjectRow>>(() =>
        {
            // objectCategory is NOT the object's class. A contact's defaultObjectCategory is CN=Person, so
            // "(objectCategory=contact)" matches nothing at all, and "(objectCategory=person)" matches mail
            // contacts as well as user accounts. Both have to be narrowed by objectClass.
            //
            // The category is still worth keeping in each filter: it is indexed and single-valued, so it is
            // what makes the search cheap. objectClass is neither.
            var categoryFilter = type switch
            {
                AdObjectType.Group => "(objectCategory=group)",
                AdObjectType.Computer => "(objectCategory=computer)",
                AdObjectType.Contact => "(&(objectCategory=person)(objectClass=contact))",
                // Not just objectCategory=person: that is a mail contact too, and this list feeds every
                // "Select manager" picker and the CSV importer's manager lookup, where binding a contact
                // where a user account was meant writes a manager nobody can log in as.
                AdObjectType.User => "(&(objectCategory=person)(objectClass=user))",
                // Unknown / Any: whatever can be a group member — users, contacts, computers and groups.
                // Contacts belong here: AD accepts one as a distribution-group member and as managedBy, and
                // both of those pickers open in this mode.
                _ => "(|(objectCategory=person)(objectCategory=group)(objectCategory=computer))",
            };
            var nameMatch = string.IsNullOrWhiteSpace(text)
                ? string.Empty
                : $"(|(cn=*{LdapFilter.EscapeValue(text)}*)(sAMAccountName=*{LdapFilter.EscapeValue(text)}*)(displayName=*{LdapFilter.EscapeValue(text)}*))";
            var filter = $"(&{categoryFilter}{nameMatch})";

            using var root = Required.CreateEntry();
            using var searcher = new DirectorySearcher(root)
            {
                SearchScope = SearchScope.Subtree,
                Filter = filter,
                PageSize = 200,
                SizeLimit = 200,
            };
            searcher.PropertiesToLoad.AddRange(new[] { "cn", "name", "distinguishedName", "description", "sAMAccountName", "objectClass" });
            searcher.Sort = new SortOption("name", SortDirection.Ascending);

            var rows = new List<AdObjectRow>();
            using var results = searcher.FindAll();
            foreach (SearchResult r in results)
            {
                var dn = GetString(r, "distinguishedName");
                if (string.IsNullOrEmpty(dn)) continue;
                var row = new AdObjectRow
                {
                    DistinguishedName = dn,
                    Name = GetString(r, "name"),
                    Type = AdObjectTypeExtensions.FromClasses(GetStrings(r, "objectClass")),
                };
                row.Values["description"] = GetString(r, "description");
                row.Values["sAMAccountName"] = GetString(r, "sAMAccountName");
                rows.Add(row);
            }
            return rows;
        }, cancellationToken);
    }

    // ---------------------------------------------------------------- Load one object

    public Task<IReadOnlyList<AdAttribute>> LoadObjectAsync(string distinguishedName, CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<AdAttribute>>(() =>
        {
            using var entry = Required.CreateEntry(distinguishedName);
            using var searcher = new DirectorySearcher(entry)
            {
                SearchScope = SearchScope.Base,
                Filter = "(objectClass=*)",
            };
            searcher.PropertiesToLoad.Add("*");
            // Constructed / back-link attributes not returned by "*":
            searcher.PropertiesToLoad.Add("directReports");
            searcher.PropertiesToLoad.Add("memberOf");

            var result = searcher.FindOne() ?? throw new InvalidOperationException("Object not found: " + distinguishedName);

            var attrs = new List<AdAttribute>();
            foreach (string prop in result.Properties.PropertyNames)
            {
                if (prop.Equals("adspath", StringComparison.OrdinalIgnoreCase)) continue;

                var meta = AttributeCatalog.Meta(prop);
                var values = result.Properties[prop];
                var attr = new AdAttribute
                {
                    LdapName = prop,
                    FriendlyName = meta.Friendly,
                    IsMultiValued = meta.IsMultiValued || values.Count > 1,
                    IsDnValued = meta.IsDnValued,
                    IsReadOnly = meta.IsReadOnly,
                };

                foreach (object? v in values)
                {
                    var raw = v?.ToString() ?? string.Empty;
                    attr.RawValues.Add(raw);
                    attr.DisplayValues.Add(meta.IsDnValued ? _resolver!.Resolve(raw) : AdValueFormatter.Format(prop, v));
                }

                attr.OriginalText = values.Count > 0 ? (values[0]?.ToString() ?? string.Empty) : string.Empty;
                attr.EditText = attr.OriginalText;
                attrs.Add(attr);
            }

            return attrs.OrderBy(a => a.FriendlyName, StringComparer.CurrentCultureIgnoreCase).ToList();
        }, cancellationToken);
    }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ReadAttributesAsync(
        string distinguishedName, IReadOnlyCollection<string> ldapNames, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyDictionary<string, IReadOnlyList<string>>>(() =>
        {
            using var entry = Required.CreateEntry(distinguishedName);
            using var searcher = new DirectorySearcher(entry) { SearchScope = SearchScope.Base, Filter = "(objectClass=*)" };
            foreach (var name in ldapNames) searcher.PropertiesToLoad.Add(name);
            var result = searcher.FindOne() ?? throw new InvalidOperationException("Object not found: " + distinguishedName);

            var values = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string prop in result.Properties.PropertyNames)
            {
                // Past about 1500 values AD renames the property ("memberOf;range=0-1499"); it is still that attribute.
                // The plain name can come back too, empty, and must not replace the values.
                var name = prop.Split(';')[0];
                if (result.Properties[prop].Count > 0 && ldapNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    values[name] = result.Properties[prop].Cast<object?>().Select(v => v?.ToString() ?? string.Empty).ToList();
            }
            return values;
        }, cancellationToken);

    public Task<ObjectBasicInfo> GetBasicInfoAsync(string distinguishedName, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            using var entry = Required.CreateEntry(distinguishedName);
            using var searcher = new DirectorySearcher(entry)
            {
                SearchScope = SearchScope.Base,
                Filter = "(objectClass=*)",
            };
            // canonicalName is a constructed attribute — it must be requested by name (a "*" load omits it).
            foreach (var p in new[] { "name", "distinguishedName", "canonicalName", "description" })
                searcher.PropertiesToLoad.Add(p);

            var result = searcher.FindOne() ?? throw new InvalidOperationException("Object not found: " + distinguishedName);
            string P(string n) => result.Properties[n].Count > 0 ? result.Properties[n][0]?.ToString() ?? string.Empty : string.Empty;

            var dn = P("distinguishedName");
            // description is multi-valued in the schema (though edited as one line) — return every value so the
            // caller can preserve the unshown ones on save.
            var descValues = result.Properties["description"].Cast<object?>()
                .Select(v => v?.ToString() ?? string.Empty)
                .Where(s => s.Length > 0)
                .ToList();
            return new ObjectBasicInfo(
                Name: P("name"),
                DistinguishedName: string.IsNullOrEmpty(dn) ? distinguishedName : dn,
                CanonicalName: P("canonicalName"),
                Description: descValues.Count > 0 ? descValues[0] : null,
                DescriptionValues: descValues);
        }, cancellationToken);
    }

    // ---------------------------------------------------------------- Writes

    public Task ApplyChangesAsync(string distinguishedName, IReadOnlyList<PendingChange> changes, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ApplyChangesCore(distinguishedName, changes), cancellationToken);
    }

    private void ApplyChangesCore(string distinguishedName, IReadOnlyList<PendingChange> changes)
    {
        using var entry = Required.CreateEntry(distinguishedName);

        // If any change touches the DACL — accidental-deletion protection, or the change-password
        // permission — restrict the security descriptor to the DACL up front, before the entry binds,
        // so ObjectSecurity reads and writes it without needing SACL privileges.
        if (changes.Any(c => c.Op is ChangeOp.Protect or ChangeOp.Unprotect
                                  or ChangeOp.SetCannotChangePassword or ChangeOp.UnsetCannotChangePassword))
            entry.Options!.SecurityMasks = SecurityMasks.Dacl;

        var needCommit = false;

        foreach (var change in changes)
        {
            switch (change.Op)
            {
                case ChangeOp.Set when IsLdapInteger(change.LdapName):
                    // Integer attributes (accountExpires INTEGER8, countryCode) don't marshal cleanly via
                    // DirectoryEntry; set them through an LDAP modify using the decimal-string representation.
                    ModifyViaLdap(distinguishedName, change.LdapName,
                        change.Values.Count > 0 ? change.Values[0] : null);
                    break;

                case ChangeOp.Clear when IsLdapInteger(change.LdapName):
                    // accountExpires "never" is 0; other integer attrs are removed entirely.
                    ModifyViaLdap(distinguishedName, change.LdapName,
                        change.LdapName.Equals("accountExpires", StringComparison.OrdinalIgnoreCase) ? "0" : null);
                    break;

                case ChangeOp.Set:
                    if (change.Values.Count == 0)
                    {
                        // Empty Set == clear; skip when already absent so we don't emit a delete for a
                        // non-existent attribute (which a DC can reject with noSuchAttribute).
                        if (entry.Properties[change.LdapName].Count > 0) { entry.Properties[change.LdapName].Clear(); needCommit = true; }
                    }
                    else if (change.Values.Count == 1)
                    {
                        entry.Properties[change.LdapName].Value = change.Values[0];
                        needCommit = true;
                    }
                    else
                    {
                        entry.Properties[change.LdapName].Value = change.Values.ToArray();
                        needCommit = true;
                    }
                    break;

                case ChangeOp.Clear:
                    // Idempotent: clearing an already-absent attribute is a no-op, not a modify-delete error.
                    if (entry.Properties[change.LdapName].Count > 0) { entry.Properties[change.LdapName].Clear(); needCommit = true; }
                    break;

                case ChangeOp.SetPasswordNeverExpires:
                    SetPasswordNeverExpires(entry, true);
                    needCommit = true;
                    break;

                case ChangeOp.UnsetPasswordNeverExpires:
                    SetPasswordNeverExpires(entry, false);
                    needCommit = true;
                    break;

                case ChangeOp.SetCannotChangePassword:
                    SetCannotChangePassword(entry, deny: true);
                    needCommit = true;
                    break;

                case ChangeOp.UnsetCannotChangePassword:
                    SetCannotChangePassword(entry, deny: false);
                    needCommit = true;
                    break;

                case ChangeOp.Enable:
                    SetEnabled(entry, true);
                    needCommit = true;
                    break;

                case ChangeOp.Disable:
                    SetEnabled(entry, false);
                    needCommit = true;
                    break;

                case ChangeOp.AddToGroups:
                    ModifyGroupMembership(distinguishedName, change.Values, add: true);
                    break;

                case ChangeOp.RemoveFromGroups:
                    ModifyGroupMembership(distinguishedName, change.Values, add: false);
                    break;

                case ChangeOp.Protect:
                    SetDeleteProtection(entry, true);
                    needCommit = true;
                    break;

                case ChangeOp.Unprotect:
                    SetDeleteProtection(entry, false);
                    needCommit = true;
                    break;
            }
        }

        if (needCommit)
            entry.CommitChanges();

        AppLog.Instance.Info($"Applied {changes.Count} change(s) to {distinguishedName}: " +
                             string.Join("; ", changes.Select(c => c.Describe())));
    }

    /// <summary>
    /// Reads the two Account-tab password options in one bind.
    /// </summary>
    /// <remarks>
    /// Together because they are shown together but stored in completely different places: one is a flag
    /// in userAccountControl, the other a pair of ACEs in the object's DACL. Two round trips to fill two
    /// adjacent checkboxes would be the only thing separating them.
    /// </remarks>
    public Task<PasswordOptions> GetPasswordOptionsAsync(string distinguishedName, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            using var entry = Required.CreateEntry(distinguishedName);
            entry.Options!.SecurityMasks = SecurityMasks.Dacl;
            var uac = entry.Properties["userAccountControl"].Value is int i ? i : NormalAccount;
            return new PasswordOptions(
                NeverExpires: (uac & DontExpirePassword) != 0,
                CannotChange: HasCannotChangePassword(entry.ObjectSecurity));
        }, cancellationToken);
    }

    /// <summary>Reads whether the object is protected from accidental deletion (Everyone:Deny Delete/DeleteTree).</summary>
    public Task<bool> GetDeletionProtectionAsync(string distinguishedName, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            using var entry = Required.CreateEntry(distinguishedName);
            // Restrict to the DACL before first access so we don't need SACL read privileges.
            entry.Options!.SecurityMasks = SecurityMasks.Dacl;
            return HasDeleteProtection(entry.ObjectSecurity);
        }, cancellationToken);
    }

    public Task DeleteObjectAsync(string distinguishedName, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            using var entry = Required.CreateEntry(distinguishedName);
            entry.DeleteTree();
            entry.CommitChanges();
            AppLog.Instance.Info($"Deleted object {distinguishedName}.");
        }, cancellationToken);
    }

    public Task<string> MoveObjectAsync(string distinguishedName, string newParentDn, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            // No-op if the object is already directly under the target (e.g. re-running a scenario on an
            // already-terminated user) — issuing the move would otherwise fail with "already exists".
            if (string.Equals(ParentDn(distinguishedName), newParentDn, StringComparison.OrdinalIgnoreCase))
                return distinguishedName;

            // A move is a modify-DN that keeps the same RDN but re-parents the object. Done over the
            // LDAP connection (ModifyDNRequest) rather than DirectoryEntry.MoveTo for predictable errors.
            var rdn = FirstRdn(distinguishedName);
            using var conn = Required.CreateLdapConnection();
            conn.SendRequest(new Protocols.ModifyDNRequest(distinguishedName, newParentDn, rdn));
            var newDn = rdn + "," + newParentDn;
            AppLog.Instance.Info($"Moved {distinguishedName} -> {newDn}.");
            return newDn;
        }, cancellationToken);
    }

    public Task<string> RenameObjectAsync(string distinguishedName, string newName, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var newDn = BuildRenamedDn(distinguishedName, newName);
            // A null new parent is a rename in place, which is all this is.
            using var conn = Required.CreateLdapConnection();
            conn.SendRequest(new Protocols.ModifyDNRequest(distinguishedName, null, FirstRdn(newDn)));
            AppLog.Instance.Info($"Renamed {distinguishedName} -> {newDn}.");
            return newDn;
        }, cancellationToken);
    }

    /// <summary>
    /// The DN an object will have once renamed to <paramref name="newName"/>: same parent, same naming
    /// attribute, the new value escaped for a raw LDAP DN. Public so the test fake builds DNs the same way.
    /// </summary>
    public static string BuildRenamedDn(string distinguishedName, string newName)
    {
        // Trimmed rather than escaped: RFC 4514 needs a leading or trailing space escaped, which EscapeDnValue
        // does not do, and a name that starts or ends with a space is a typing slip anyway.
        var value = (newName ?? string.Empty).Trim();
        if (value.Length == 0) throw new ArgumentException("A name is required.", nameof(newName));

        // Keep the naming attribute the object already has (CN for users and groups, OU for an OU).
        var rdn = FirstRdn(distinguishedName);
        var eq = rdn.IndexOf('=');
        if (eq <= 0) throw new InvalidOperationException($"'{distinguishedName}' has no naming attribute to rename.");
        // EscapeDnValue, not EscapeRdn: this is a raw LDAP DN, and EscapeRdn adds the ADsPath "\/" escape that
        // only ADSI's Children.Add understands.
        var newRdn = rdn[..eq] + "=" + EscapeDnValue(value);
        var parent = ParentDn(distinguishedName);
        return string.IsNullOrEmpty(parent) ? newRdn : newRdn + "," + parent;
    }

    public Task<string?> GetObjectGuidAsync(string distinguishedName, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(distinguishedName)) return null;
            try
            {
                using var entry = Required.CreateEntry(distinguishedName);
                entry.RefreshCache(new[] { "objectGUID" });
                return entry.Properties["objectGUID"].Value is byte[] { Length: 16 } bytes
                    ? new Guid(bytes).ToString()
                    : null;
            }
            catch (COMException ex) when (IsNoSuchObject(ex)) { return null; }
        }, cancellationToken);

    public Task<string?> FindDnByGuidAsync(string objectGuid, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            if (!Guid.TryParse(objectGuid, out var guid)) return null;
            // ADSI binds by GUID through the "<GUID=…>" form, which takes the octet string as AD stores it.
            // Guid.ToByteArray gives exactly that order, which is not the order of the dashed text.
            var octets = string.Concat(guid.ToByteArray().Select(b => b.ToString("x2")));
            return DnOfBoundEntry($"<GUID={octets}>");
        }, cancellationToken);

    public Task<string?> FindDnBySidAsync(string sid, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var text = (sid ?? string.Empty).Trim();
            if (!text.StartsWith("S-", StringComparison.OrdinalIgnoreCase)) return null;
            return DnOfBoundEntry($"<SID={text}>");
        }, cancellationToken);

    /// <summary>
    /// Binds to an ADSI "&lt;GUID=…&gt;" or "&lt;SID=…&gt;" path and returns the object's DN, or null when
    /// nothing answers to it.
    /// </summary>
    private string? DnOfBoundEntry(string specialPath)
    {
        try
        {
            using var entry = Required.CreateEntry(specialPath);
            entry.RefreshCache(new[] { "distinguishedName" });
            return entry.Properties["distinguishedName"].Value as string;
        }
        catch (COMException ex) when (IsNoSuchObject(ex)) { return null; }
    }

    /// <summary>
    /// "There is no such object on the server" (0x80072030), as opposed to a refusal or a dead connection,
    /// which must not be mistaken for an answer of "nothing there".
    /// </summary>
    private static bool IsNoSuchObject(COMException ex) => ex.ErrorCode == unchecked((int)0x80072030);

    public Task<IReadOnlyList<string>> FindAddressOwnersAsync(string address, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<string>>(() =>
        {
            var bare = (address ?? string.Empty).Trim();
            if (bare.StartsWith("smtp:", StringComparison.OrdinalIgnoreCase)) bare = bare[5..];
            if (bare.Length == 0) return Array.Empty<string>();
            var esc = LdapFilter.EscapeValue(bare);
            using var root = Required.CreateEntry();
            // proxyAddresses compares without regard to case, so "smtp:" also finds a primary "SMTP:" entry.
            using var searcher = new DirectorySearcher(root)
            {
                SearchScope = SearchScope.Subtree,
                Filter = $"(|(mail={esc})(proxyAddresses=smtp:{esc}))",
                PageSize = 100,
            };
            searcher.PropertiesToLoad.Add("distinguishedName");
            using var results = searcher.FindAll();
            var owners = new List<string>();
            foreach (SearchResult r in results)
            {
                var dn = GetString(r, "distinguishedName");
                if (!string.IsNullOrEmpty(dn)) owners.Add(dn);
            }
            return owners;
        }, cancellationToken);

    public Task<IReadOnlyList<string>> FindUpnOwnersAsync(string upn, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<string>>(() =>
        {
            var value = (upn ?? string.Empty).Trim();
            if (value.Length == 0) return Array.Empty<string>();
            using var root = Required.CreateEntry();
            using var searcher = new DirectorySearcher(root)
            {
                SearchScope = SearchScope.Subtree,
                Filter = $"(userPrincipalName={LdapFilter.EscapeValue(value)})",
                PageSize = 100,
            };
            searcher.PropertiesToLoad.Add("distinguishedName");
            using var results = searcher.FindAll();
            var owners = new List<string>();
            foreach (SearchResult r in results)
            {
                var dn = GetString(r, "distinguishedName");
                if (!string.IsNullOrEmpty(dn)) owners.Add(dn);
            }
            return owners;
        }, cancellationToken);

    public Task ResetPasswordAsync(
        string distinguishedName, string newPassword, bool mustChangeAtNextLogon, bool unlock,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            using var entry = Required.CreateEntry(distinguishedName);
            if (!TrySetPassword(entry, newPassword, distinguishedName))
                throw new InvalidOperationException(
                    "Could not set the password over this connection. The channel must be encrypted — connect over " +
                    "LDAPS, or ensure the bind uses Kerberos sign+seal (the default for a domain-joined client).");
            // pwdLastSet = 0 forces a change at next logon; -1 stamps "now" (no forced change).
            entry.Properties["pwdLastSet"].Value = mustChangeAtNextLogon ? 0 : -1;
            entry.CommitChanges();

            if (unlock)
                ModifyViaLdap(distinguishedName, "lockoutTime", "0");

            // Password is intentionally never written to the log.
            AppLog.Instance.Info(
                $"Reset password for {distinguishedName} (mustChangeAtNextLogon={mustChangeAtNextLogon}, unlock={unlock}).");
        }, cancellationToken);
    }

    public Task UnlockAccountAsync(string distinguishedName, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            // Unlock is simply lockoutTime = 0; written via LDAP since it's an INTEGER8/LargeInteger.
            ModifyViaLdap(distinguishedName, "lockoutTime", "0");
            AppLog.Instance.Info($"Unlocked account {distinguishedName}.");
        }, cancellationToken);
    }

    public Task<UserCreateResult> CreateUserAsync(
        string ouDn, IReadOnlyDictionary<string, string> attributes, IEnumerable<string> groupDns,
        string? password, bool enabled, bool mustChangePassword,
        IReadOnlyList<string>? proxyAddresses = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            if (!attributes.TryGetValue("cn", out var cn) || string.IsNullOrWhiteSpace(cn))
                throw new InvalidOperationException("A common name (cn) is required to create a user.");

            using var ou = Required.CreateEntry(ouDn);
            var user = ou.Children.Add($"CN={EscapeRdn(cn)}", "user");
            try
            {
                var integerAttrs = new List<(string Key, string Value)>();
                foreach (var (key, value) in attributes)
                {
                    if (key.Equals("cn", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    if (IsLdapInteger(key)) { integerAttrs.Add((key, value)); continue; } // set via LDAP after create
                    user.Properties[key].Value = value;
                }

                // Proxy addresses (multi-valued).
                var proxies = proxyAddresses?.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct().ToArray();
                if (proxies is { Length: > 0 })
                    user.Properties["proxyAddresses"].Value = proxies;

                user.CommitChanges(); // object is created disabled

                // Integer attributes (e.g. countryCode) don't marshal via DirectoryEntry — set them via LDAP.
                var newDnEarly = user.Properties["distinguishedName"].Value?.ToString() ?? $"CN={cn},{ouDn}";
                foreach (var (key, value) in integerAttrs)
                    ModifyViaLdap(newDnEarly, key, value);

                var passwordSet = false;
                if (!string.IsNullOrEmpty(password))
                    passwordSet = TrySetPassword(user, password, newDnEarly);

                var uac = NormalAccount;
                if (!(enabled && passwordSet)) uac |= AccountDisable;
                user.Properties["userAccountControl"].Value = uac;

                if (passwordSet)
                    user.Properties["pwdLastSet"].Value = mustChangePassword ? 0 : -1;

                user.CommitChanges();

                var newDn = user.Properties["distinguishedName"].Value?.ToString() ?? $"CN={cn},{ouDn}";
                ModifyGroupMembership(newDn, groupDns.ToList(), add: true);
                var finalEnabled = enabled && passwordSet;
                AppLog.Instance.Info($"Created user {newDn} (enabled={finalEnabled}, passwordSet={passwordSet}).");
                return new UserCreateResult(newDn, passwordSet, finalEnabled);
            }
            finally
            {
                user.Dispose();
            }
        }, cancellationToken);
    }

    public Task<GroupCreateResult> CreateGroupAsync(
        string parentDn, string name, string samAccountName, GroupScope scope, GroupCategory category,
        string? description, string? managedByDn, bool protectFromDeletion,
        IReadOnlyList<string>? initialMemberDns = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var groupName = name?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(groupName))
                throw new InvalidOperationException("A group name is required.");
            var sam = samAccountName?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(sam))
                throw new InvalidOperationException("A group logon name (sAMAccountName) is required.");

            string newDn;
            using (var parent = Required.CreateEntry(parentDn))
            {
                var group = parent.Children.Add($"CN={EscapeRdn(groupName)}", "group");
                try
                {
                    // groupType MUST be set before the first commit — AD requires it at creation, and deferring it
                    // to the generic integer path (it's flagged IsInteger) would create the group with a default
                    // type first. Build() returns a SIGNED int because the security bit overflows Int32.
                    group.Properties["groupType"].Value = GroupTypeClassifier.Build(scope, category);
                    // Not schema-mandatory, but AD invents a junk backward-compatibility value if it's omitted.
                    group.Properties["sAMAccountName"].Value = sam;
                    var desc = description?.Trim();
                    if (!string.IsNullOrWhiteSpace(desc)) group.Properties["description"].Value = desc;
                    group.CommitChanges();
                    // Read back the canonical DN; the fallback uses the escaped RDN so it stays a valid DN.
                    // Fallback uses DN escaping (not the ADsPath variant) — the value is consumed as a DN and
                    // LdapPath re-escapes '/' itself, so escaping it here too would double it.
                    newDn = group.Properties["distinguishedName"].Value?.ToString() ?? $"CN={EscapeDnValue(groupName)},{parentDn}";
                }
                finally { group.Dispose(); }
            }

            // The group now EXISTS. Each step below is a separate write that can fail on its own, so a failure is
            // recorded as a non-fatal warning — never report a failed create over an object that was created.
            string? managedByError = null;
            if (!string.IsNullOrWhiteSpace(managedByDn))
            {
                try
                {
                    ApplyChangesCore(newDn, new[]
                    {
                        new PendingChange { Op = ChangeOp.Set, LdapName = "managedBy", FriendlyName = "Managed by", Values = { managedByDn!.Trim() } },
                    });
                }
                catch (Exception ex)
                {
                    managedByError = Friendly(ex);
                    AppLog.Instance.Warn($"Created group {newDn} but could not set managedBy: {managedByError}");
                }
            }

            string? membersError = null;
            var members = initialMemberDns?.Where(d => !string.IsNullOrWhiteSpace(d)).ToList() ?? new List<string>();
            var membersAdded = members.Count;
            if (members.Count > 0)
            {
                try { ModifyMembers(newDn, members, add: true); }
                catch (Exception ex)
                {
                    // The batch is ONE atomic LDAP modify, so a single member the group's scope forbids drops them
                    // all. Retry per member so the legal ones land and the warning can name the offenders.
                    AppLog.Instance.Warn($"Batch member add failed on {newDn} ({Friendly(ex)}); retrying one at a time.");
                    var failed = new List<string>();
                    foreach (var memberDn in members)
                    {
                        try { ModifyMembers(newDn, new[] { memberDn }, add: true); }
                        catch (Exception single) { failed.Add($"{memberDn} — {Friendly(single)}"); }
                    }
                    membersAdded = members.Count - failed.Count;
                    if (failed.Count > 0)
                    {
                        membersError = string.Join("; ", failed);
                        AppLog.Instance.Warn($"Created group {newDn} but could not add {failed.Count} of {members.Count} member(s): {membersError}");
                    }
                }
            }

            string? protectionError = null;
            if (protectFromDeletion)
            {
                try { ApplyChangesCore(newDn, new[] { new PendingChange { Op = ChangeOp.Protect } }); }
                catch (Exception ex)
                {
                    protectionError = Friendly(ex);
                    AppLog.Instance.Warn($"Created group {newDn} but could not apply accidental-deletion protection: {protectionError}");
                }
            }

            // Report what actually landed, not what was requested — this Info line is the audit trail.
            var memberNote = members.Count == 0 ? string.Empty
                : membersError is null ? $", {members.Count} initial member(s)"
                : $", {membersAdded} of {members.Count} initial member(s) added";
            AppLog.Instance.Info($"Created {GroupTypeClassifier.Describe(unchecked((uint)GroupTypeClassifier.Build(scope, category)))} "
                              + $"group {newDn} (sAMAccountName={sam}{memberNote})"
                              + (protectFromDeletion && protectionError is null ? " (protected from accidental deletion)." : "."));
            return new GroupCreateResult(newDn, protectionError, managedByError, membersError);
        }, cancellationToken);
    }

    public Task<(string Dn, string? ProtectionError)> CreateOrganizationalUnitAsync(
        string parentDn, string name, bool protectFromDeletion, string? description,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<(string, string?)>(() =>
        {
            var ouName = name?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(ouName))
                throw new InvalidOperationException("An OU name is required.");

            string newDn;
            using (var parent = Required.CreateEntry(parentDn))
            {
                var ou = parent.Children.Add($"OU={EscapeRdn(ouName)}", "organizationalUnit");
                try
                {
                    var desc = description?.Trim();
                    if (!string.IsNullOrWhiteSpace(desc)) ou.Properties["description"].Value = desc;
                    ou.CommitChanges();
                    // Read back the canonical DN; the fallback uses DN escaping (LdapPath adds the '/' escape).
                    newDn = ou.Properties["distinguishedName"].Value?.ToString() ?? $"OU={EscapeDnValue(ouName)},{parentDn}";
                }
                finally { ou.Dispose(); }
            }

            // The OU now exists. Accidental-deletion protection is a SEPARATE DACL write (reusing the shared
            // apply path) that can fail on its own — e.g. Create-Child granted but WriteDacl denied. Treat that
            // as a non-fatal warning so we never report failure over an OU that was actually created.
            string? protectionError = null;
            if (protectFromDeletion)
            {
                try { ApplyChangesCore(newDn, new[] { new PendingChange { Op = ChangeOp.Protect } }); }
                catch (Exception ex)
                {
                    protectionError = Friendly(ex);
                    AppLog.Instance.Warn($"Created OU {newDn} but could not apply accidental-deletion protection: {protectionError}");
                }
            }
            AppLog.Instance.Info($"Created OU {newDn}"
                + (protectFromDeletion && protectionError is null ? " (protected from accidental deletion)." : "."));
            return (newDn, protectionError);
        }, cancellationToken);
    }

    public async Task<BulkResult> BulkApplyAsync(
        IReadOnlyList<AdObjectRow> targets, IReadOnlyList<PendingChange> changes,
        IProgress<int>? progress = null, CancellationToken cancellationToken = default,
        Func<AdObjectRow, Task>? beforeEach = null)
    {
        AppLog.Instance.Info($"Bulk operation starting on {targets.Count} object(s): " +
                             string.Join("; ", changes.Select(c => c.Describe())));

        var items = new List<BulkItemResult>(targets.Count);
        var done = 0;
        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (beforeEach is not null) await beforeEach(target);
            try
            {
                await Task.Run(() => ApplyChangesCore(target.DistinguishedName, changes), cancellationToken);
                items.Add(new BulkItemResult(target.DistinguishedName, target.Name, true, null));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Instance.Warn($"Bulk change failed for {target.DistinguishedName}: {Friendly(ex)}");
                items.Add(new BulkItemResult(target.DistinguishedName, target.Name, false, Friendly(ex)));
            }
            progress?.Report(++done);
        }

        var result = new BulkResult(items);
        AppLog.Instance.Info($"Bulk operation finished: {result.SuccessCount} succeeded, {result.FailureCount} failed.");
        return result;
    }

    public Task<GroupMembersResult> GetGroupMembersAsync(string groupDn, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var dns = new List<string>();
            var truncated = false;
            var sawMemberProperty = false;
            using var entry = Required.CreateEntry(groupDn);

            // AD caps one attribute read at ~1500 values and answers a ranged request with the property RENAMED to
            // "member;range=<start>-<end>", or "…-*" on the final chunk. Walk the chunks until the server says it's
            // the last one; asking for "member" alone would silently return nothing for a large group.
            var start = 0;
            var chunks = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++chunks > 2000) // ~3M members: the server isn't advancing the range — bail rather than spin
                {
                    AppLog.Instance.Warn($"Stopped reading members of {groupDn} after {chunks} range requests; the list is incomplete.");
                    truncated = true;
                    break;
                }

                using var searcher = new DirectorySearcher(entry)
                {
                    SearchScope = SearchScope.Base,
                    Filter = "(objectClass=*)",
                };
                searcher.PropertiesToLoad.Add($"member;range={start}-*");
                var result = searcher.FindOne();
                if (result is null) break;

                // Find whichever name the server used for this chunk (ranged, or plain "member" for a small group).
                var prop = result.Properties.PropertyNames.Cast<string>()
                    .FirstOrDefault(p => p.StartsWith("member;range=", StringComparison.OrdinalIgnoreCase))
                    ?? (result.Properties.Contains("member") ? "member" : null);
                // No member property at all. That is EITHER a genuinely empty group OR one whose `member` we may
                // not read — LDAP omits the attribute identically in both cases, so this can't be called "empty".
                if (prop is null) break;
                sawMemberProperty = true;

                var values = result.Properties[prop];
                foreach (var v in values)
                    if (v?.ToString() is { Length: > 0 } dn) dns.Add(dn);

                // "…-*" marks the final chunk; a plain "member" answer is never ranged.
                if (prop.Equals("member", StringComparison.OrdinalIgnoreCase)
                    || prop.EndsWith("-*", StringComparison.Ordinal)
                    || values.Count == 0) break;

                // Continue from the END THE SERVER REPORTED ("member;range=0-1499" → next request starts at 1500).
                // Deriving it from values.Count instead would loop forever if a server ever repeated a chunk.
                var dash = prop.LastIndexOf('-');
                if (dash < 0 || !int.TryParse(prop[(dash + 1)..], out var end) || end < start)
                {
                    // Couldn't work out where to continue — stop, but say the list is incomplete rather than
                    // returning a partial one that looks whole.
                    AppLog.Instance.Warn($"Could not parse the member range '{prop}' on {groupDn}; the list is incomplete.");
                    truncated = true;
                    break;
                }
                start = end + 1;
            }

            // Names come from each DN's RDN, NOT NameResolver.Resolve: resolving is a bind per member, which on a
            // large group meant thousands of synchronous round-trips before the caller could even show a prompt.
            var members = dns.Select(dn => new GroupMember(NameResolver.RdnFallback(dn), dn)).ToList();
            // "No member attribute and nothing read" is the ambiguous case, and the ONLY one worth paying a
            // second round trip to settle.
            var unconfirmed = !sawMemberProperty && members.Count == 0 && !ConfirmedEmpty(groupDn, cancellationToken);
            return new GroupMembersResult(members, truncated, unconfirmed);
        }, cancellationToken);
    }

    /// <summary>
    /// Whether a group with no readable <c>member</c> attribute is genuinely empty.
    ///
    /// Active Directory omits <c>member</c> identically for an empty group and for one whose membership the
    /// caller may not read, so that attribute alone cannot tell them apart. Taking the cautious reading and
    /// calling every such group "possibly unreadable" is no better: an empty group is ordinary, so the
    /// warning fired constantly and meant nothing — which is how a real unreadable group would have been
    /// scrolled past.
    ///
    /// The BACK-LINK settles it. <c>memberOf</c> is maintained on each MEMBER object and is read under that
    /// object's own ACL, not the group's, so a group whose <c>member</c> is hidden still has members
    /// pointing back at it. One indexed, single-result search: a hit means the membership really is
    /// unreadable, nothing found means the group really is empty.
    ///
    /// Neither side counts primary-group membership (Domain Users and the like), which <c>member</c> does not
    /// hold either — so the two agree. Cross-domain members appear in this domain as foreign security
    /// principals, and those carry <c>memberOf</c> like anything else.
    /// </summary>
    /// <returns>True when the group is confirmed empty; false when it could not be confirmed.</returns>
    private bool ConfirmedEmpty(string groupDn, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var root = Required.CreateEntry();
            using var searcher = new DirectorySearcher(root)
            {
                SearchScope = SearchScope.Subtree,
                Filter = $"(memberOf={LdapFilter.EscapeValue(groupDn)})",
            };
            searcher.PropertiesToLoad.Add("distinguishedName");

            if (searcher.FindOne() is null) return true;

            AppLog.Instance.Warn(
                $"The member attribute of {groupDn} returned nothing, but the group HAS members (found via "
                + "memberOf) — the membership is not readable with these permissions.");
            return false;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // Unsettled, so say unsettled. Claiming the group is empty on the strength of a failed check is
            // the one answer that could get a group deleted on a false premise.
            AppLog.Instance.Warn($"Could not confirm whether {groupDn} is empty: {ex.Message}");
            return false;
        }
    }

    public Task AddMembersAsync(string groupDn, IReadOnlyList<string> memberDns, CancellationToken cancellationToken = default) =>
        Task.Run(() => ModifyMembers(groupDn, memberDns, add: true), cancellationToken);

    public Task RemoveMembersAsync(string groupDn, IReadOnlyList<string> memberDns, CancellationToken cancellationToken = default) =>
        Task.Run(() => ModifyMembers(groupDn, memberDns, add: false), cancellationToken);

    /// <summary>Adds/removes members on a single group's <c>member</c> attribute.</summary>
    private void ModifyMembers(string groupDn, IReadOnlyList<string> memberDns, bool add)
    {
        var wanted = memberDns.Where(dn => !string.IsNullOrWhiteSpace(dn)).Select(dn => dn.Trim()).ToList();
        if (wanted.Count == 0) return;
        ApplyMemberChange(groupDn, wanted, add);
        AppLog.Instance.Info(
            $"{(add ? "Added" : "Removed")} {wanted.Count} member(s) {(add ? "to" : "from")} group {groupDn}.");
    }

    // LDAP result codes for the ways a membership write can fail by being unnecessary (RFC 4511 §4.1.9).
    private const int LdapNoSuchAttribute = 16;        // removing a value the attribute does not hold
    private const int LdapAttributeOrValueExists = 20; // adding a value it already holds, per the RFC
    // ...and what Active Directory ACTUALLY answers for a member that is already in the group: 68, the code
    // meant for adding an ENTRY that already exists, which surfaces as "The object exists." Found the only
    // way it could be found, by doing it against a real domain controller.
    private const int LdapEntryAlreadyExists = 68;

    /// <summary>
    /// Markers in a domain controller's extended error that mean a membership change was unnecessary.
    ///
    /// Matched as well as the result code, because AD's choice of code is not the one RFC 4511 implies and
    /// is not worth betting on a second time. These strings are safe to match: the extended error is
    /// protocol text the DC sends in English whatever the locale, unlike the exception MESSAGE, which .NET
    /// localises. 0x562 and 0x561 are ERROR_MEMBER_IN_ALIAS and ERROR_MEMBER_NOT_IN_ALIAS.
    /// </summary>
    private static readonly string[] AlreadyMemberMarkers = { "ENTRY_EXISTS", "ATT_OR_VAL_EXISTS", "00000562" };
    private static readonly string[] NotMemberMarkers = { "NO_ATTRIBUTE_OR_VAL", "00000561" };

    /// <summary>
    /// True when the directory refused a membership write because it already agrees with what was asked.
    ///
    /// This is the whole correctness model for membership writes. The old code decided beforehand, with
    /// <c>PropertyValueCollection.Contains</c>, and got it wrong twice over: that comparison is ordinal
    /// CASE-SENSITIVE while AD compares distinguished names case-insensitively, and the property cache it
    /// searched holds only the first ~1500 values of a large group. A DN that arrived in different casing —
    /// from a CSV, from Entra's onPremisesDistinguishedName, from an older export — made a REMOVE find
    /// nothing, skip silently, and report success while the person was still in the group.
    ///
    /// Asking the directory instead of guessing cannot be wrong about either. Takes plain values rather than
    /// a ResultCode so the rule can be exercised from the test suites, which run under a PowerShell that
    /// ships an older System.DirectoryServices.Protocols and cannot load this assembly's version of it.
    ///
    /// Both the code AND the extended error are consulted. The first version of this trusted RFC 4511 and
    /// accepted only 20 for an add; AD answers 68, so adding somebody to a group they were already in
    /// reported a failure. Nothing was written wrongly — the write really was unnecessary — but the app said
    /// it had failed, which is the same class of lie in the opposite direction.
    /// </summary>
    internal static bool IsMembershipNoOp(int resultCode, bool add, string? serverError = null)
    {
        var byCode = add
            ? resultCode is LdapAttributeOrValueExists or LdapEntryAlreadyExists
            : resultCode == LdapNoSuchAttribute;
        if (byCode) return true;

        if (string.IsNullOrEmpty(serverError)) return false;
        foreach (var marker in add ? AlreadyMemberMarkers : NotMemberMarkers)
            if (serverError.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// Applies one directed add/delete of <paramref name="memberDns"/> on <paramref name="groupDn"/>'s
    /// <c>member</c> attribute. A directed LDAP modify, not a read-modify-write: the DC compares the DNs
    /// itself, case-insensitively and against the whole attribute rather than a truncated client-side cache.
    /// </summary>
    private void ApplyMemberChange(string groupDn, IReadOnlyList<string> memberDns, bool add)
    {
        using var conn = Required.CreateLdapConnection();
        ApplyMembershipPolicy(
            memberDns, add,
            send: batch => conn.SendRequest(MemberModify(groupDn, batch, add)),
            resultCodeOf: LdapResultCodeOf,
            serverErrorOf: LdapServerErrorOf,
            describe: Friendly,
            note: message => AppLog.Instance.Info($"{groupDn}: {message}"));
    }

    /// <summary>
    /// How a membership write decides what counts as done, separated from the LDAP transport so it can be
    /// exercised without a domain controller — this is the app's most dangerous write path and the one whose
    /// failures are silent.
    ///
    /// The whole set goes in one request first, because that is one round trip for the ordinary case. If the
    /// DC rejects it, the request is retried ONE MEMBER AT A TIME: a single bad value aborts an entire LDAP
    /// modify, and the old read-modify-write did one commit at the end, so one duplicate DN threw away every
    /// other add in the call. Per member, each is judged on its own and the good ones still land.
    ///
    /// A member that is already in the state asked for is success. The caller asked for a state, not for an
    /// event, and treating "already a member" as a failure would make re-running a termination scenario —
    /// which is exactly what an operator does after a partial failure — report broken.
    /// </summary>
    /// <param name="send">Performs one modify carrying the given values. Throws on refusal.</param>
    /// <param name="resultCodeOf">The LDAP result code behind an exception, or null if it was not one.</param>
    /// <param name="serverErrorOf">The directory's own extended error behind an exception, if it carried one.</param>
    /// <param name="describe">Renders an exception for an operator.</param>
    /// <param name="note">Records something worth knowing that is not a failure.</param>
    internal static void ApplyMembershipPolicy(
        IReadOnlyList<string> memberDns,
        bool add,
        Action<IReadOnlyList<string>> send,
        Func<Exception, int?> resultCodeOf,
        Func<Exception, string?> serverErrorOf,
        Func<Exception, string> describe,
        Action<string> note)
    {
        if (memberDns.Count == 0) return;

        try
        {
            send(memberDns);
            return;
        }
        catch (Exception ex)
        {
            if (memberDns.Count == 1)
            {
                // Nothing to salvage by retrying a single value, so answer now: either the directory already
                // agreed, or this is a real failure and the caller should see the directory's own words.
                if (IsMembershipNoOp(resultCodeOf(ex) ?? -1, add, serverErrorOf(ex))) return;
                throw;
            }
            note($"a batched membership change was rejected ({resultCodeOf(ex)?.ToString() ?? describe(ex)}); "
                 + "retrying one member at a time so the rest still apply");
        }

        var failures = new List<string>();
        var applied = 0;
        foreach (var memberDn in memberDns)
        {
            try
            {
                send(new[] { memberDn });
                applied++;
            }
            catch (Exception ex) when (IsMembershipNoOp(resultCodeOf(ex) ?? -1, add, serverErrorOf(ex)))
            {
                // Already in the state asked for.
            }
            catch (Exception ex)
            {
                failures.Add($"{NameResolver.RdnFallback(memberDn)}: {describe(ex)}");
            }
        }

        if (failures.Count == 0) return;

        // Say what DID happen as well as what did not: the caller is about to tell an operator whether the
        // group is now what they asked for, and "some of it worked" is the answer they need.
        throw new InvalidOperationException(
            $"Could not {(add ? "add" : "remove")} {failures.Count} of {memberDns.Count} member(s) "
            + $"{(add ? "to" : "from")} the group ({applied} succeeded). "
            + string.Join("; ", failures.Take(5))
            + (failures.Count > 5 ? $" (+{failures.Count - 5} more)" : string.Empty));
    }

    // The same refusal reaches this code as two different exception types depending on the path:
    // LdapConnection throws a DirectoryOperationException carrying a response, while lower-level failures
    // arrive as an LdapException carrying the server text and its own code. Both are read.
    private static int? LdapResultCodeOf(Exception ex) => ex switch
    {
        Protocols.DirectoryOperationException { Response: { } r } => (int)r.ResultCode,
        Protocols.LdapException ldap => ldap.ErrorCode,
        _ => null,
    };

    private static string? LdapServerErrorOf(Exception ex) => ex switch
    {
        Protocols.DirectoryOperationException { Response: { } r } => r.ErrorMessage,
        Protocols.LdapException ldap => ldap.ServerErrorMessage,
        DirectoryServicesCOMException com => com.ExtendedErrorMessage,
        _ => null,
    };

    /// <summary>One add-values or delete-values modify against a group's <c>member</c> attribute.</summary>
    private static Protocols.ModifyRequest MemberModify(string groupDn, IReadOnlyList<string> memberDns, bool add)
    {
        var mod = new Protocols.DirectoryAttributeModification
        {
            Name = "member",
            Operation = add ? Protocols.DirectoryAttributeOperation.Add : Protocols.DirectoryAttributeOperation.Delete,
        };
        foreach (var dn in memberDns) mod.Add(dn);
        return new Protocols.ModifyRequest(groupDn, mod);
    }

    /// <summary>
    /// Sets a user's password. Tries ADSI <c>SetPassword</c> first (it negotiates LDAPS or the Kerberos
    /// set-password protocol). If that fails — typically because there's no LDAPS listener — it falls back to
    /// writing <c>unicodePwd</c> directly over the current connection. AD accepts a unicodePwd write on any
    /// ENCRYPTED channel, and the non-LDAPS bind here uses LDAP sign+seal (Sealing), so this succeeds without
    /// LDAPS. Returns true if either method set the password (it is never written to the log).
    /// </summary>
    private static bool TrySetPassword(DirectoryEntry user, string password, string dnForLog)
    {
        try
        {
            user.Invoke("SetPassword", new object[] { password });
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Instance.Warn($"ADSI SetPassword failed for {dnForLog}; falling back to unicodePwd over the sealed channel. {Friendly(ex)}");
        }

        try
        {
            // unicodePwd = the password as a UTF-16LE string wrapped in double quotes.
            var quoted = System.Text.Encoding.Unicode.GetBytes("\"" + password + "\"");
            user.Properties["unicodePwd"].Value = quoted;
            user.CommitChanges();
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Instance.Warn($"Setting unicodePwd failed for {dnForLog} (the connection may not be encrypted). {Friendly(ex)}");
            return false;
        }
    }

    public Task<bool> ExistsAsync(string distinguishedName, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(distinguishedName)) return false;
            try
            {
                using var entry = Required.CreateEntry(distinguishedName);
                _ = entry.NativeObject; // forces the bind; throws if the object is gone
                return true;
            }
            catch { return false; }
        }, cancellationToken);

    public Task<IReadOnlySet<string>> FindExistingSamAccountNamesAsync(
        IEnumerable<string> samAccountNames, CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlySet<string>>(() =>
        {
            var wanted = samAccountNames
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (wanted.Count == 0) return found;

            // sAMAccountName is unique across all security principals (users, computers, groups), so we don't
            // restrict by objectClass. Chunk the OR clause so a large batch can't blow past the filter-size limit.
            foreach (var chunk in wanted.Chunk(100))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var clauses = string.Concat(chunk.Select(s => $"(sAMAccountName={LdapFilter.EscapeValue(s)})"));
                using var root = Required.CreateEntry();
                using var searcher = new DirectorySearcher(root)
                {
                    SearchScope = SearchScope.Subtree,
                    Filter = $"(|{clauses})",
                    PageSize = 500,
                };
                searcher.PropertiesToLoad.Add("sAMAccountName");

                using var results = searcher.FindAll();
                foreach (SearchResult r in results)
                {
                    var sam = GetString(r, "sAMAccountName");
                    if (!string.IsNullOrEmpty(sam)) found.Add(sam);
                }
            }
            return found;
        }, cancellationToken);
    }

    public Task<IReadOnlyDictionary<string, string>> GetGroupTypesAsync(
        IReadOnlyList<string> distinguishedNames, CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyDictionary<string, string>>(() =>
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (distinguishedNames is null || distinguishedNames.Count == 0) return map;

            // Resolve all DNs in one query from the domain root, ORing them in the filter rather than
            // round-tripping per group. Chunk the OR clause so a very large memberOf can't blow past
            // the server's filter-size limit.
            foreach (var chunk in distinguishedNames.Chunk(100))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var clauses = string.Concat(chunk.Select(dn => $"(distinguishedName={LdapFilter.EscapeValue(dn)})"));
                using var root = Required.CreateEntry();
                using var searcher = new DirectorySearcher(root)
                {
                    SearchScope = SearchScope.Subtree,
                    Filter = $"(&(objectClass=group)(|{clauses}))",
                    PageSize = 500,
                };
                searcher.PropertiesToLoad.AddRange(new[] { "distinguishedName", "groupType" });

                using var results = searcher.FindAll();
                foreach (SearchResult r in results)
                {
                    var dn = GetString(r, "distinguishedName");
                    if (string.IsNullOrEmpty(dn)) continue;
                    map[dn] = GroupTypeClassifier.Describe(GetString(r, "groupType"));
                }
            }
            return map;
        }, cancellationToken);
    }

    /// <summary>
    /// The inverse of <see cref="ModifyMembers"/>: one member, several groups. Same correctness model — the
    /// directory decides whether the change is needed, so a differently-cased DN and a group with more than
    /// ~1500 members both behave the same as the easy case.
    /// </summary>
    private void ModifyGroupMembership(string memberDn, IReadOnlyList<string> groupDns, bool add)
    {
        if (string.IsNullOrWhiteSpace(memberDn)) return;
        var member = memberDn.Trim();
        foreach (var groupDn in groupDns)
        {
            if (string.IsNullOrWhiteSpace(groupDn)) continue;
            ApplyMemberChange(groupDn.Trim(), new[] { member }, add);
        }
    }

    /// <summary>The first (leftmost) RDN of a DN, e.g. "CN=Jane Doe,OU=Sales,DC=x" → "CN=Jane Doe". Honors backslash-escaped commas.</summary>
    public static string FirstRdn(string dn)
    {
        for (var i = 0; i < dn.Length; i++)
            if (dn[i] == ',' && (i == 0 || dn[i - 1] != '\\'))
                return dn[..i];
        return dn;
    }

    /// <summary>The parent container DN, e.g. "CN=Jane Doe,OU=Sales,DC=x" → "OU=Sales,DC=x" (empty if none).</summary>
    public static string ParentDn(string dn)
    {
        var rdn = FirstRdn(dn);
        return rdn.Length >= dn.Length ? string.Empty : dn[(rdn.Length + 1)..];
    }

    /// <summary>
    /// Integer (INTEGER/INTEGER8) attributes are written via an LDAP modify using the decimal-string
    /// representation rather than through DirectoryEntry (which can't marshal them from a string). The
    /// two names are kept explicit as a defensive fallback; the catalog covers the rest (e.g. primaryGroupID).
    /// </summary>
    private static bool IsLdapInteger(string ldapName) =>
        AttributeCatalog.IsInteger(ldapName) ||
        ldapName.Equals("accountExpires", StringComparison.OrdinalIgnoreCase) ||
        ldapName.Equals("countryCode", StringComparison.OrdinalIgnoreCase);

    /// <summary>Replaces an attribute via an LDAP ModifyRequest; a null value deletes the attribute.</summary>
    private void ModifyViaLdap(string dn, string attribute, string? value)
    {
        using var conn = Required.CreateLdapConnection();
        var mod = new Protocols.DirectoryAttributeModification
        {
            Name = attribute,
            Operation = Protocols.DirectoryAttributeOperation.Replace,
        };
        if (value is not null)
            mod.Add(value);
        conn.SendRequest(new Protocols.ModifyRequest(dn, mod));
    }

    private static void SetEnabled(DirectoryEntry entry, bool enabled)
    {
        var current = entry.Properties["userAccountControl"].Value is int i ? i : NormalAccount;
        entry.Properties["userAccountControl"].Value = enabled ? current & ~AccountDisable : current | AccountDisable;
    }

    /// <summary>
    /// Flips DONT_EXPIRE_PASSWORD on the live entry, read-modify-write.
    /// </summary>
    /// <remarks>
    /// Reads the CURRENT value off the bound entry rather than writing an integer computed when the pane
    /// loaded. userAccountControl is one attribute carrying a dozen unrelated flags, so writing a stale
    /// whole value would silently revert anything changed in between — a disable from another window, or
    /// a smartcard requirement set in ADUC — while appearing to touch only this checkbox.
    /// </remarks>
    private static void SetPasswordNeverExpires(DirectoryEntry entry, bool on)
    {
        var current = entry.Properties["userAccountControl"].Value is int i ? i : NormalAccount;
        entry.Properties["userAccountControl"].Value = ApplyPasswordNeverExpires(current, on);
    }

    /// <summary>The userAccountControl value with DONT_EXPIRE_PASSWORD set or cleared, and nothing else touched.</summary>
    internal static int ApplyPasswordNeverExpires(int userAccountControl, bool on) =>
        on ? userAccountControl | DontExpirePassword : userAccountControl & ~DontExpirePassword;

    /// <summary>
    /// Grants or denies the user the Change Password right, on both Everyone and SELF.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is how “User cannot change password” is actually stored. The userAccountControl bit that
    /// reports it (0x40) is documented as not assignable by writing userAccountControl: it reflects this
    /// permission, so setting the bit achieves nothing and the checkbox would appear to do nothing.
    /// </para>
    /// <para>
    /// BOTH trustees, because that is what the permission means and what ADUC writes. Denying only SELF
    /// leaves Everyone's allow in place, and the user keeps the right through it.
    /// </para>
    /// <para>
    /// Existing explicit ACEs for this right on these two trustees are stripped first, so the result is
    /// the same whether the account arrived with a deny, an allow, or nothing — and a second save does
    /// not stack duplicate ACEs onto the object.
    /// </para>
    /// </remarks>
    private static void SetCannotChangePassword(DirectoryEntry entry, bool deny) =>
        ApplyCannotChangePassword(entry.ObjectSecurity, deny);

    /// <summary>
    /// The ACE work behind <see cref="SetCannotChangePassword"/>, on a security descriptor rather than an
    /// entry so it can be exercised without a domain controller.
    /// </summary>
    internal static void ApplyCannotChangePassword(ActiveDirectorySecurity security, bool deny)
    {
        foreach (ActiveDirectoryAccessRule rule in
                 security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
        {
            if (!IsChangePasswordAce(rule)) continue;
            security.RemoveAccessRuleSpecific(rule);
        }

        var type = deny ? AccessControlType.Deny : AccessControlType.Allow;
        foreach (var sid in new[] { EveryoneSid, SelfSid })
            security.AddAccessRule(new ActiveDirectoryAccessRule(
                sid, ActiveDirectoryRights.ExtendedRight, type, ChangePasswordRight));
    }

    /// <summary>An explicit ACE for the Change Password right on Everyone or SELF.</summary>
    private static bool IsChangePasswordAce(ActiveDirectoryAccessRule rule) =>
        rule.ObjectType == ChangePasswordRight
        && (rule.ActiveDirectoryRights & ActiveDirectoryRights.ExtendedRight) != 0
        && rule.IdentityReference is SecurityIdentifier sid
        && (sid == EveryoneSid || sid == SelfSid);

    /// <summary>
    /// True when the user is denied the Change Password right.
    /// </summary>
    /// <remarks>
    /// Requires a deny for BOTH trustees, matching what <see cref="SetCannotChangePassword"/> writes and
    /// what Microsoft's own read procedure specifies. Explicit ACEs only, deliberately: the checkbox can
    /// only add and remove explicit ones, so reporting an inherited deny as “ticked” would show a state
    /// the operator then could not untick from here.
    /// </remarks>
    internal static bool HasCannotChangePassword(ActiveDirectorySecurity security)
    {
        bool everyone = false, self = false;
        foreach (ActiveDirectoryAccessRule rule in
                 security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
        {
            if (!IsChangePasswordAce(rule) || rule.AccessControlType != AccessControlType.Deny) continue;
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (sid == EveryoneSid) everyone = true;
            else if (sid == SelfSid) self = true;
        }
        return everyone && self;
    }

    /// <summary>
    /// Adds or removes the Everyone:Deny Delete/DeleteTree ACE that marks accidental-deletion protection.
    /// Idempotent: it strips any existing matching deny ACE first, then re-adds it only when protecting.
    /// The caller commits (so it can be batched with other edits on the same entry).
    /// </summary>
    private static void SetDeleteProtection(DirectoryEntry entry, bool protect)
    {
        var security = entry.ObjectSecurity;
        foreach (ActiveDirectoryAccessRule rule in
                 security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Deny
                && rule.IdentityReference is SecurityIdentifier sid && sid == EveryoneSid
                && (rule.ActiveDirectoryRights & DeleteRights) != 0)
                security.RemoveAccessRuleSpecific(rule);
        }
        if (protect)
            security.AddAccessRule(new ActiveDirectoryAccessRule(EveryoneSid, DeleteRights, AccessControlType.Deny));
    }

    /// <summary>Parses a search result's ntSecurityDescriptor (DACL) and reports deletion protection.</summary>
    private static bool ReadDeleteProtection(SearchResult r)
    {
        if (!r.Properties.Contains("ntSecurityDescriptor") || r.Properties["ntSecurityDescriptor"].Count == 0
            || r.Properties["ntSecurityDescriptor"][0] is not byte[] bytes || bytes.Length == 0)
            return false;
        try
        {
            var security = new ActiveDirectorySecurity();
            security.SetSecurityDescriptorBinaryForm(bytes);
            return HasDeleteProtection(security);
        }
        catch { return false; } // unreadable/foreign SD: treat as not protected rather than failing the search
    }

    /// <summary>True when Everyone is denied both Delete and DeleteTree (accumulated across explicit deny ACEs).</summary>
    private static bool HasDeleteProtection(ActiveDirectorySecurity security)
    {
        ActiveDirectoryRights denied = 0;
        foreach (ActiveDirectoryAccessRule rule in
                 security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Deny
                && rule.IdentityReference is SecurityIdentifier sid && sid == EveryoneSid)
                denied |= rule.ActiveDirectoryRights;
        }
        return (denied & DeleteRights) == DeleteRights;
    }

    // ---------------------------------------------------------------- Helpers

    /// <summary>Column projection: resolves DN-valued columns and formats typed values.</summary>
    private string ProjectColumn(SearchResult result, string ldapName)
    {
        if (!result.Properties.Contains(ldapName)) return string.Empty;
        var values = result.Properties[ldapName];
        if (values.Count == 0) return string.Empty;

        var meta = AttributeCatalog.Meta(ldapName);
        if (meta.IsDnValued)
        {
            var dns = values.Cast<object?>().Select(o => o?.ToString() ?? string.Empty).Where(s => s.Length > 0);
            return string.Join("; ", _resolver!.ResolveMany(dns));
        }
        return values.Count > 1
            ? AdValueFormatter.FormatMulti(ldapName, values.Cast<object?>())
            : AdValueFormatter.Format(ldapName, values[0]);
    }

    private static IEnumerable<string> RequiredProps(IReadOnlyList<string> columns)
    {
        var props = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "distinguishedName", "name", "objectClass", "userAccountControl",
        };
        foreach (var c in columns) props.Add(c);
        return props;
    }

    private static string GetString(SearchResult r, string prop) =>
        r.Properties.Contains(prop) && r.Properties[prop].Count > 0
            ? r.Properties[prop][0]?.ToString() ?? string.Empty
            : string.Empty;

    private static IEnumerable<string> GetStrings(SearchResult r, string prop) =>
        r.Properties.Contains(prop)
            ? r.Properties[prop].Cast<object?>().Select(o => o?.ToString() ?? string.Empty)
            : Enumerable.Empty<string>();

    /// <summary>RFC 4514 escaping for a value inside a DN ('\' first so the escapes added after aren't doubled).
    /// Deliberately does NOT touch '/', which is legal in a DN — <see cref="ConnectionState.LdapPath"/> adds the
    /// ADsPath escape when it builds an LDAP:// path, so escaping it here as well would double it.</summary>
    private static string EscapeDnValue(string value) =>
        value.Replace("\\", "\\\\").Replace(",", "\\,").Replace("+", "\\+").Replace("\"", "\\\"")
             .Replace("<", "\\<").Replace(">", "\\>").Replace(";", "\\;").Replace("=", "\\=").Replace("#", "\\#");

    /// <summary>Escaping for an RDN handed to ADSI's <c>Children.Add</c>: DN escaping plus '/', the ADsPath
    /// component separator (ADSI un-escapes it, so the object is still named literally, e.g. "Sales/Marketing").</summary>
    private static string EscapeRdn(string value) => EscapeDnValue(value).Replace("/", "\\/");

    /// <summary>Turns directory exceptions into short, user-facing messages.</summary>
    // ---------------------------------------------------------------- Deleted Objects (AD Recycle Bin)

    /// <inheritdoc />
    public Task<DeletedObjectsResult> ListDeletedObjectsAsync(bool includeRecycled, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            // Feature state first, and separately: it is informational, so failing to read it must still
            // leave the list readable. A domain where the Partitions container is unreadable is reported as
            // "not enabled", which is the safe way round -- it under-promises what can be restored.
            var (enabled, lifetime) = ReadRecycleBinState();
            var baseDn = DeletedObjects.ContainerDn(Required.DefaultNamingContext);

            try
            {
                using var conn = Required.CreateLdapConnection();
                var rows = new List<DeletedObjectRow>();

                var request = new Protocols.SearchRequest(
                    baseDn, DeletedObjects.Filter(includeRecycled), Protocols.SearchScope.OneLevel,
                    "msDS-LastKnownRDN", "cn", "distinguishedName", "lastKnownParent",
                    "whenChanged", "objectClass", "sAMAccountName", "isRecycled", "objectGUID");

                // Show Deleted Objects. Marked CRITICAL on purpose: a server that silently ignored it would
                // answer with an empty result set, and an empty result set here reads as "nothing has been
                // deleted". Better to be told the control was refused than to be quietly misinformed.
                request.Controls.Add(new Protocols.DirectoryControl(
                    DeletedObjects.ShowDeletedControlOid, null, true, true));

                // The container holds everything deleted inside the whole lifetime, which is thousands of
                // objects in a domain that has been running a while -- well past the server's default page
                // size, where an unpaged search would stop short and present itself as complete.
                var paging = new Protocols.PageResultRequestControl(1000);
                request.Controls.Add(paging);

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var response = (Protocols.SearchResponse)conn.SendRequest(request);

                    foreach (Protocols.SearchResultEntry entry in response.Entries)
                    {
                        var dn = Attr(entry, "distinguishedName") is { Length: > 0 } d ? d : entry.DistinguishedName;
                        if (string.IsNullOrEmpty(dn)) continue;

                        rows.Add(new DeletedObjectRow(
                            Name: DeletedObjects.DisplayName(Attr(entry, "msDS-LastKnownRDN"), Attr(entry, "cn")),
                            DistinguishedName: dn,
                            Type: AdObjectTypeExtensions.FromClasses(AttrAll(entry, "objectClass")),
                            LastKnownParent: Attr(entry, "lastKnownParent"),
                            // Not a DateTime here, unlike the ADSI path: LDAP hands back a generalized-time
                            // string such as 20260928140211.0Z.
                            DeletedOn: DeletedObjects.ParseGeneralizedTime(Attr(entry, "whenChanged")),
                            SamAccountName: Attr(entry, "sAMAccountName"),
                            IsRecycled: string.Equals(Attr(entry, "isRecycled"), "TRUE", StringComparison.OrdinalIgnoreCase),
                            ObjectGuid: GuidText(entry, "objectGUID")));
                    }

                    var cookie = response.Controls
                        .OfType<Protocols.PageResultResponseControl>()
                        .FirstOrDefault()?.Cookie;
                    if (cookie is null || cookie.Length == 0) break;
                    paging.Cookie = cookie;
                }

                // Newest first: an operator opening this is almost always looking for something deleted in
                // the last few minutes, not browsing six months of history.
                rows.Sort((a, b) => Nullable.Compare(b.DeletedOn, a.DeletedOn));
                return new DeletedObjectsResult(DeletedObjectsStatus.Ok, rows, enabled, lifetime, null);
            }
            catch (OperationCanceledException) { throw; }
            catch (Protocols.DirectoryOperationException ex)
            {
                var detail = ex.Response?.ErrorMessage;
                if (string.IsNullOrWhiteSpace(detail)) detail = ex.Message;
                return new DeletedObjectsResult(
                    DeletedObjects.ClassifyLdap((int?)ex.Response?.ResultCode ?? -1, detail),
                    Array.Empty<DeletedObjectRow>(), enabled, lifetime, Describe(detail, baseDn));
            }
            catch (Protocols.LdapException ex)
            {
                var detail = string.IsNullOrWhiteSpace(ex.ServerErrorMessage) ? ex.Message : ex.ServerErrorMessage;
                return new DeletedObjectsResult(
                    DeletedObjects.ClassifyLdap(ex.ErrorCode, detail),
                    Array.Empty<DeletedObjectRow>(), enabled, lifetime, Describe(detail, baseDn));
            }
            catch (Exception ex)
            {
                return new DeletedObjectsResult(
                    DeletedObjectsStatus.Failed, Array.Empty<DeletedObjectRow>(), enabled, lifetime,
                    Describe(Friendly(ex), baseDn));
            }

            // The DN that was actually asked for. Without it "not found" is a dead end; with it, the next
            // person can paste it into another tool and see for themselves.
            static string Describe(string? detail, string dn) =>
                string.IsNullOrWhiteSpace(detail) ? $"(searching {dn})" : $"{detail!.Trim()} (searching {dn})";
        }, cancellationToken);
    }

    private static string Attr(Protocols.SearchResultEntry entry, string name)
    {
        var attr = entry.Attributes[name];
        if (attr is null || attr.Count == 0) return string.Empty;
        return attr.GetValues(typeof(string)) is { Length: > 0 } values ? (string)values[0] : string.Empty;
    }

    private static IEnumerable<string> AttrAll(Protocols.SearchResultEntry entry, string name)
    {
        var attr = entry.Attributes[name];
        if (attr is null || attr.Count == 0) yield break;
        foreach (var v in attr.GetValues(typeof(string))) if (v is string s) yield return s;
    }

    private static string GuidText(Protocols.SearchResultEntry entry, string name)
    {
        var attr = entry.Attributes[name];
        if (attr is null || attr.Count == 0) return string.Empty;
        return attr.GetValues(typeof(byte[])) is { Length: > 0 } values && values[0] is byte[] { Length: 16 } bytes
            ? new Guid(bytes).ToString()
            : string.Empty;
    }

    /// <summary>
    /// Whether the Recycle Bin is enabled and how long deletions stay recoverable.
    /// </summary>
    /// <remarks>
    /// Both live in the CONFIGURATION naming context, which is not the domain one and cannot be derived
    /// from it: in a multi-domain forest the configuration partition belongs to the forest root, so
    /// "CN=Configuration," + defaultNamingContext is wrong for every child domain. It is read from RootDSE
    /// instead, which costs one extra round trip when this window opens and nothing the rest of the time.
    /// </remarks>
    private (bool Enabled, int LifetimeDays) ReadRecycleBinState()
    {
        try
        {
            string? configNc;
            using (var rootDse = Required.CreateRootDse())
                configNc = rootDse.Properties["configurationNamingContext"]?.Value as string;

            if (string.IsNullOrWhiteSpace(configNc))
                return (false, DeletedObjects.DefaultLifetimeDays);

            bool enabled;
            using (var partitions = Required.CreateEntry($"CN=Partitions,{configNc}"))
                enabled = DeletedObjects.IsRecycleBinEnabled(ValuesOf(partitions, "msDS-EnabledFeature"));

            using var ds = Required.CreateEntry($"CN=Directory Service,CN=Windows NT,CN=Services,{configNc}");
            return (enabled, DeletedObjects.ResolveLifetimeDays(
                IntOf(ds, "msDS-deletedObjectLifetime"), IntOf(ds, "tombstoneLifetime")));
        }
        catch (Exception ex)
        {
            // Informational only. The listing below is what the operator came for.
            AppLog.Instance.Warn("Could not read the AD Recycle Bin state: " + Friendly(ex));
            return (false, DeletedObjects.DefaultLifetimeDays);
        }
    }

    private static IEnumerable<string> ValuesOf(DirectoryEntry entry, string prop)
    {
        var values = entry.Properties[prop];
        if (values is null) yield break;
        foreach (var v in values) if (v is string s) yield return s;
    }

    private static int? IntOf(DirectoryEntry entry, string prop) =>
        entry.Properties[prop]?.Value is int i ? i : null;

    internal static string Friendly(Exception ex)
    {
        switch (ex)
        {
            case DirectoryServicesCOMException com:
                var detail = string.IsNullOrWhiteSpace(com.ExtendedErrorMessage) ? com.Message : com.ExtendedErrorMessage;
                return Explain(detail.Trim());
            case Protocols.LdapException ldap:
                return Explain(string.IsNullOrWhiteSpace(ldap.ServerErrorMessage) ? ldap.Message : ldap.ServerErrorMessage);
            default:
                return ex.Message;
        }
    }

    /// <summary>
    /// Puts a sentence in front of the directory's own wording for the failures an operator actually meets.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The server text is kept, never replaced — it is what gets pasted into a ticket, and a DSID is how
    /// Microsoft support locates a failure. This only adds the sentence that says what to do about it.
    /// </para>
    /// <para>
    /// Matched on the numeric problem code rather than the English, which is localised on a non-English DC.
    /// “NO_OBJECT” in particular reached the status bar verbatim after deleting an OU, where all it means
    /// is that the tree is showing something the directory no longer has.
    /// </para>
    /// </remarks>
    internal static string Explain(string serverMessage)
    {
        if (string.IsNullOrWhiteSpace(serverMessage)) return serverMessage;

        var lead = serverMessage switch
        {
            _ when serverMessage.Contains("problem 2001", StringComparison.Ordinal) =>
                "That object no longer exists in the directory — it may have been deleted or moved. Press F5 to refresh.",
            _ when serverMessage.Contains("problem 5003", StringComparison.Ordinal) =>
                "The directory rejected that name as malformed.",
            _ when serverMessage.Contains("problem 6005", StringComparison.Ordinal) =>
                "An object with that name already exists there.",
            _ when serverMessage.Contains("problem 4003", StringComparison.Ordinal) =>
                "An object with that name already exists there.",
            _ => null,
        };
        return lead is null ? serverMessage : lead + "\n\n" + serverMessage;
    }
}
