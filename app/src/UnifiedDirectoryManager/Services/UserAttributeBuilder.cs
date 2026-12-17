using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UnifiedDirectoryManager.Models;

namespace UnifiedDirectoryManager.Services;

/// <summary>
/// Resolves a new-user template plus per-user inputs into a concrete LDAP attribute set. This is the
/// single source of truth for the token logic ({first}, {last}, {sam}, …), the computed
/// sAMAccountName/cn, and the suggested mail/UPN/proxy values — shared by the single-user New User
/// wizard and the bulk-create engine so both produce identical accounts.
/// </summary>
public static class UserAttributeBuilder
{
    /// <summary>Per-user inputs layered over a template. String fields hold the effective values
    /// (already containing any suggestion the caller chose to seed); blank means "not specified".</summary>
    public sealed record Input
    {
    /// <summary>
    /// The template to layer the per-user values over, or null for a user built from scratch.
    /// </summary>
    /// <remarks>
    /// Null is a supported shape, not a degenerate one. Everything below the template loop already
    /// derives cn, sAMAccountName, displayName and the UPN from the typed names alone — the template only
    /// ever supplied DEFAULTS over the top. So “no template” needed the loop skipped and nothing else.
    /// </remarks>
        public UserTemplate? Template { get; init; }

        /// <summary>
        /// Attributes typed for this user directly, rather than coming from a template. Applied AFTER the
        /// template defaults, so an explicit value wins — the same rule the mail / UPN / employee-ID fields
        /// already follow.
        /// </summary>
        public IReadOnlyDictionary<string, string>? ExtraAttributes { get; init; }

        /// <summary>
        /// Attributes the form shows as fields of its own, prefilled from the template. The template's default for
        /// them is NOT applied separately: the field is the whole story, so one the operator cleared stays empty
        /// rather than the default coming back unseen. Null (a CSV row, say) applies every template default.
        /// </summary>
        public IReadOnlyCollection<string>? FormOwnedAttributes { get; init; }
        public string FirstName { get; init; } = string.Empty;
        public string MiddleName { get; init; } = string.Empty;
        public string LastName { get; init; } = string.Empty;
        public string Initials { get; init; } = string.Empty;
        public string SamOverride { get; init; } = string.Empty;
        public string UpnSuffix { get; init; } = string.Empty;
        public string Email { get; init; } = string.Empty;
        public string Upn { get; init; } = string.Empty;
        public string? ManagerDn { get; init; }
        public string ProxyAddressesText { get; init; } = string.Empty;

        /// <summary>
        /// Employee ID, entered per user. A template cannot usefully supply this the way it supplies
        /// department or company: it is unique to the person and normally comes from HR, so there is no
        /// default or token pattern that fits. Blank means "do not write it".
        /// </summary>
        public string EmployeeId { get; init; } = string.Empty;

        /// <summary>What this input's naming tokens resolve to.</summary>
        public NameTokens Tokens => new(FirstName, MiddleName, LastName, Initials, UpnSuffix);
    }

    /// <summary>
    /// Everything a naming pattern's tokens can stand for, minus the template. Split out from
    /// <see cref="Input"/> so a caller holding names but no template — Copy User — can use the shared
    /// resolver instead of keeping a copy of it. Keeping a copy is exactly what went wrong: the fork
    /// resolved {upnSuffix} untrimmed, so the same template produced a UPN with a trailing space from Copy
    /// User and a clean one from New User, and the trailing space was written into AD.
    /// </summary>
    public sealed record NameTokens(
        string FirstName = "",
        string MiddleName = "",
        string LastName = "",
        string Initials = "",
        string UpnSuffix = "");

    /// <summary>Template-derived suggestions for the editable mail/UPN/proxy fields.</summary>
    public sealed record Suggestions(string Email, string Upn, string ProxyText);

    /// <summary>The resolved attribute set plus the resolved (multi-valued) proxy addresses.</summary>
    public sealed record Built(IReadOnlyDictionary<string, string> Attributes, IReadOnlyList<string> Proxies);

    /// <summary>Computes the sanitized sAMAccountName from the override, the template pattern, or the default.</summary>
    public static string ComputeSam(Input i)
    {
        var samPattern = i.SamOverride;
        if (string.IsNullOrWhiteSpace(samPattern))
            i.Template?.AttributeDefaults.TryGetValue("sAMAccountName", out samPattern);
        if (string.IsNullOrWhiteSpace(samPattern)) samPattern = "{first}.{last}";
        return SanitizeSam(Resolve(i, samPattern, sam: string.Empty));
    }

    /// <summary>Resolves the template's mail/UPN/proxy patterns into suggested values for the entered name.</summary>
    public static Suggestions Suggest(Input i)
    {
        var sam = ComputeSam(i);

        // Without a template there are no patterns, so the suggestions fall back to what can be derived
        // from the typed name: a UPN from the logon name and suffix, and nothing for mail or proxies.
        var defaults = i.Template?.AttributeDefaults;
        var email = defaults is not null && defaults.TryGetValue("mail", out var mailPat)
            ? Resolve(i, mailPat, sam) : string.Empty;
        var upn = defaults is not null && defaults.TryGetValue("userPrincipalName", out var upnPat)
            ? Resolve(i, upnPat, sam)
            : (!string.IsNullOrWhiteSpace(i.UpnSuffix) && !string.IsNullOrWhiteSpace(sam) ? $"{sam}@{i.UpnSuffix.Trim()}" : string.Empty);
        var proxy = string.Join(Environment.NewLine,
            (i.Template?.ProxyAddressPatterns ?? new List<string>())
                .Select(p => Resolve(i, p, sam)).Where(s => !string.IsNullOrWhiteSpace(s)));

        return new Suggestions(email, upn, proxy);
    }

    /// <summary>The display name the template's pattern, or "{first} {last}", makes of the entered names.</summary>
    public static string SuggestDisplayName(Input i)
    {
        var pattern = i.Template is not null && i.Template.AttributeDefaults.TryGetValue("displayName", out var p) && !string.IsNullOrWhiteSpace(p)
            ? p : "{first} {last}";
        return Resolve(i, pattern, ComputeSam(i)).Trim();
    }

    /// <summary>Resolves the template defaults + computed cn/sam/upn + explicit overrides into a concrete attribute set.</summary>
    public static Built Build(Input i)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sam = ComputeSam(i);

        foreach (var (ldap, pattern) in i.Template?.AttributeDefaults ?? new Dictionary<string, string>())
        {
            if (ldap.Equals("sAMAccountName", StringComparison.OrdinalIgnoreCase)) continue;
            if (i.FormOwnedAttributes?.Contains(ldap, StringComparer.OrdinalIgnoreCase) == true) continue;
            var value = Resolve(i, pattern, sam);
            if (!string.IsNullOrWhiteSpace(value)) result[ldap] = value;
        }

        // Typed for this user, so they beat the template's defaults. sAMAccountName is excluded for the
        // same reason it is above: it is computed, and letting it be set here would let the logon name
        // disagree with the UPN and cn derived from it.
        // Tokens resolve here too: a field prefilled from a template default can hold one.
        foreach (var (ldap, value) in i.ExtraAttributes ?? new Dictionary<string, string>())
        {
            if (ldap.Equals("sAMAccountName", StringComparison.OrdinalIgnoreCase)) continue;
            var resolved = Resolve(i, value ?? string.Empty, sam);
            if (!string.IsNullOrWhiteSpace(resolved)) result[ldap] = resolved.Trim();
        }

        // Ensure the essentials exist.
        result["sAMAccountName"] = sam;
        if (!result.ContainsKey("givenName") && !string.IsNullOrWhiteSpace(i.FirstName)) result["givenName"] = i.FirstName.Trim();
        if (!result.ContainsKey("sn") && !string.IsNullOrWhiteSpace(i.LastName)) result["sn"] = i.LastName.Trim();
        if (!result.ContainsKey("middleName") && !string.IsNullOrWhiteSpace(i.MiddleName)) result["middleName"] = i.MiddleName.Trim();
        if (!result.ContainsKey("displayName")) result["displayName"] = $"{i.FirstName} {i.LastName}".Trim();
        if (!result.ContainsKey("cn")) result["cn"] = result.TryGetValue("displayName", out var dn) && !string.IsNullOrWhiteSpace(dn) ? dn : sam;
        if (!result.ContainsKey("userPrincipalName") && !string.IsNullOrWhiteSpace(i.UpnSuffix)) result["userPrincipalName"] = $"{sam}@{i.UpnSuffix.Trim()}";

        // Explicit Email / UPN / Employee ID fields override whatever the template produced.
        if (!string.IsNullOrWhiteSpace(i.Email)) result["mail"] = i.Email.Trim();
        if (!string.IsNullOrWhiteSpace(i.Upn)) result["userPrincipalName"] = i.Upn.Trim();
        if (!string.IsNullOrWhiteSpace(i.EmployeeId)) result["employeeID"] = i.EmployeeId.Trim();

        // Manager (DN): the explicit value is authoritative — overrides any template default, or clears it.
        if (!string.IsNullOrWhiteSpace(i.ManagerDn)) result["manager"] = i.ManagerDn;
        else result.Remove("manager");

        var attributes = result.Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
                               .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        return new Built(attributes, ResolveProxies(i.ProxyAddressesText));
    }

    /// <summary>Splits the multi-line proxy-addresses text into trimmed, non-empty entries.</summary>
    public static IReadOnlyList<string> ResolveProxies(string proxyText) =>
        proxyText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>
    /// Resolves one naming pattern. THE single source of truth for what a token means — New User, Bulk
    /// Create and Copy User all come through here, so a token added to this switch reaches every creation
    /// path, and none of them can quietly disagree about trimming.
    /// </summary>
    public static string Resolve(NameTokens t, string pattern, string sam)
    {
        if (string.IsNullOrEmpty(pattern)) return string.Empty;
        return Regex.Replace(pattern,
            "{(first|last|middle|firstInitial|lastInitial|middleInitial|initials|sam|upnSuffix)}",
            m => m.Groups[1].Value.ToLowerInvariant() switch
            {
                "first" => t.FirstName.Trim(),
                "last" => t.LastName.Trim(),
                "middle" => t.MiddleName.Trim(),
                "firstinitial" => Initial(t.FirstName),
                "lastinitial" => Initial(t.LastName),
                "middleinitial" => Initial(t.MiddleName),
                "initials" => t.Initials.Trim(),
                "sam" => sam,
                "upnsuffix" => t.UpnSuffix.Trim(),
                _ => m.Value,
            }, RegexOptions.IgnoreCase);
    }

    private static string Resolve(Input i, string pattern, string sam) => Resolve(i.Tokens, pattern, sam);

    private static string Initial(string name)
    {
        var trimmed = name.Trim();
        return trimmed.Length > 0 ? trimmed[..1] : string.Empty;
    }

    /// <summary>
    /// Sanitizes a resolved value into a valid sAMAccountName: folds accents to ASCII (José → jose),
    /// drops every special character — including hyphen and underscore — keeping only ASCII letters,
    /// digits, and the "." separator from a "{first}.{last}"-style pattern, then lowercases. Leading/
    /// trailing dots (such as a trailing "." while the last name hasn't been typed yet) are trimmed.
    /// Shared by the single-user New User wizard, Copy User, and the bulk-create engine so all three
    /// produce identically-conventioned logon names.
    /// </summary>
    public static string SanitizeSam(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var folded = FoldDiacritics(value);
        var sb = new StringBuilder(folded.Length);
        foreach (var c in folded)
            if (c < 128 && (char.IsLetterOrDigit(c) || c == '.'))
                sb.Append(c);
        return sb.ToString().Trim('.').ToLowerInvariant();
    }

    /// <summary>Decomposes accented characters and strips the combining marks (é → e, ñ → n).</summary>
    private static string FoldDiacritics(string s)
    {
        var decomposed = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        return sb.ToString();
    }
}
