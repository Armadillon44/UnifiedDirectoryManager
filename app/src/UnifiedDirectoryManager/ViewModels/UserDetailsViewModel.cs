using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnifiedDirectoryManager.Services;

namespace UnifiedDirectoryManager.ViewModels;

/// <summary>
/// The organization, contact and address details every user-creating form offers, and the "Other attributes" rows
/// for anything else: one model behind one control (<c>UserDetailsFields</c>), hosted by New User, Copy User, the
/// batch rows of Bulk Create (through New User) and the template editor.
/// </summary>
/// <remarks>
/// It exists because the forms had drifted apart: New User offered title, company and description only when
/// creating from scratch, Copy User had no company or description at all, Bulk Create dropped what was typed into
/// them, and the template editor reached them only through generic rows. One model means one place to add a field.
/// </remarks>
public partial class UserDetailsViewModel : ObservableObject
{
    /// <summary>The attributes the dedicated fields own. An "Other attributes" row for one of them is redundant.</summary>
    public static readonly IReadOnlyList<string> OwnedLdap = new[]
    {
        "title", "department", "company", "physicalDeliveryOfficeName", "telephoneNumber", "description",
        "streetAddress", "l", "st", "postalCode", "co", "c", "countryCode",
    };

    [ObservableProperty] private string _jobTitle = string.Empty;
    [ObservableProperty] private string _department = string.Empty;
    [ObservableProperty] private string _company = string.Empty;
    [ObservableProperty] private string _office = string.Empty;
    [ObservableProperty] private string _telephone = string.Empty;
    [ObservableProperty] private string _description = string.Empty;
    [ObservableProperty] private string _street = string.Empty;
    [ObservableProperty] private string _city = string.Empty;
    [ObservableProperty] private string _state = string.Empty;
    [ObservableProperty] private string _postalCode = string.Empty;
    [ObservableProperty] private CountryInfo _selectedCountry = Services.Countries.NotSet;

    public IReadOnlyList<CountryInfo> Countries => Services.Countries.All;

    /// <summary>Any other attribute, picked from the catalogue. Empty unless the operator adds one.</summary>
    public ObservableCollection<TemplateAttributeRow> ExtraAttributeRows { get; } = new();

    /// <summary>Raised when anything here changes, so the host can refresh a preview.</summary>
    public event Action? Changed;

    /// <summary>What each field was last given by <see cref="ApplyDefaults"/>, so an edit is never overwritten.</summary>
    private readonly Dictionary<string, string> _applied = new(StringComparer.OrdinalIgnoreCase);

    public UserDetailsViewModel()
    {
        ExtraAttributeRows.CollectionChanged += (_, e) =>
        {
            foreach (TemplateAttributeRow r in e.NewItems ?? Array.Empty<TemplateAttributeRow>()) r.PropertyChanged += (_, _) => Changed?.Invoke();
            Changed?.Invoke();
        };
        PropertyChanged += (_, e) => { if (e.PropertyName != nameof(Countries)) Changed?.Invoke(); };
    }

    [RelayCommand] private void AddExtraAttribute() => ExtraAttributeRows.Add(new TemplateAttributeRow());

    [RelayCommand]
    private void RemoveExtraAttribute(TemplateAttributeRow? row)
    {
        if (row is not null) ExtraAttributeRows.Remove(row);
    }

    /// <summary>Each dedicated field's attribute and its current value.</summary>
    private IEnumerable<(string Ldap, string Value)> Fields()
    {
        yield return ("title", JobTitle);
        yield return ("department", Department);
        yield return ("company", Company);
        yield return ("physicalDeliveryOfficeName", Office);
        yield return ("telephoneNumber", Telephone);
        yield return ("description", Description);
        yield return ("streetAddress", Street);
        yield return ("l", City);
        yield return ("st", State);
        yield return ("postalCode", PostalCode);
    }

    private void Set(string ldap, string value)
    {
        switch (ldap.ToLowerInvariant())
        {
            case "title": JobTitle = value; break;
            case "department": Department = value; break;
            case "company": Company = value; break;
            case "physicaldeliveryofficename": Office = value; break;
            case "telephonenumber": Telephone = value; break;
            case "description": Description = value; break;
            case "streetaddress": Street = value; break;
            case "l": City = value; break;
            case "st": State = value; break;
            case "postalcode": PostalCode = value; break;
        }
    }

    private static CountryInfo CountryFrom(IReadOnlyDictionary<string, string> values) =>
        Services.Countries.ByAlpha2(values.TryGetValue("c", out var c) ? c : null)
        ?? Services.Countries.ByName(values.TryGetValue("co", out var co) ? co : null)
        ?? Services.Countries.NotSet;

    /// <summary>
    /// Everything here as attributes: the fields that have a value, the country as its three attributes, then the
    /// rows, a later row winning a duplicate as the screen implies. Empty values are left out: nothing is cleared.
    /// </summary>
    public Dictionary<string, string> ToAttributes()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (ldap, value) in Fields())
            if (!string.IsNullOrWhiteSpace(value)) result[ldap] = value.Trim();
        if (!string.IsNullOrEmpty(SelectedCountry.Alpha2))
        {
            result["co"] = SelectedCountry.Name;
            result["c"] = SelectedCountry.Alpha2;
            result["countryCode"] = SelectedCountry.Numeric.ToString();
        }
        foreach (var row in ExtraAttributeRows)
            if (!string.IsNullOrWhiteSpace(row.LdapName) && !string.IsNullOrWhiteSpace(row.Value))
                result[row.LdapName.Trim()] = row.Value.Trim();
        return result;
    }

    /// <summary>
    /// Fills every field from <paramref name="values"/>, replacing what is there, and (when
    /// <paramref name="extrasAsRows"/>) lists the rest as "Other attributes" rows, except <paramref name="notRows"/>,
    /// which the host form shows elsewhere. For a source user or a batch row: values that belong to this one person.
    /// </summary>
    public void Load(IReadOnlyDictionary<string, string> values, bool extrasAsRows, IEnumerable<string>? notRows = null)
    {
        foreach (var (ldap, _) in Fields().ToList()) Set(ldap, values.TryGetValue(ldap, out var v) ? v : string.Empty);
        SelectedCountry = CountryFrom(values);
        _applied.Clear();
        ExtraAttributeRows.Clear();
        if (!extrasAsRows) return;
        var skip = new HashSet<string>(OwnedLdap.Concat(notRows ?? Array.Empty<string>()), StringComparer.OrdinalIgnoreCase);
        foreach (var (ldap, value) in values)
            if (!skip.Contains(ldap) && !string.IsNullOrWhiteSpace(value))
                ExtraAttributeRows.Add(new TemplateAttributeRow { LdapName = ldap, Value = value });
    }

    /// <summary>
    /// Lays <paramref name="values"/> over what the fields hold now: each field it has a value for takes it, and
    /// the rest of it becomes "Other attributes" rows, except <paramref name="notRows"/>. For a Bulk Create row
    /// opened in the form, on top of its template's defaults.
    /// </summary>
    public void Overlay(IReadOnlyDictionary<string, string> values, IEnumerable<string>? notRows = null)
    {
        foreach (var (ldap, _) in Fields().ToList())
            if (values.TryGetValue(ldap, out var v)) Set(ldap, v);
        if (values.ContainsKey("c") || values.ContainsKey("co")) SelectedCountry = CountryFrom(values);
        var skip = new HashSet<string>(OwnedLdap.Concat(notRows ?? Array.Empty<string>()), StringComparer.OrdinalIgnoreCase);
        foreach (var (ldap, value) in values)
        {
            if (skip.Contains(ldap) || string.IsNullOrWhiteSpace(value)) continue;
            var existing = ExtraAttributeRows.FirstOrDefault(r => string.Equals(r.LdapName, ldap, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) existing.Value = value;
            else ExtraAttributeRows.Add(new TemplateAttributeRow { LdapName = ldap, Value = value });
        }
    }

    /// <summary>
    /// Puts a template's defaults into the fields, leaving alone any field the operator has changed since the last
    /// defaults went in: picking a different template must not throw away what was typed.
    /// </summary>
    public void ApplyDefaults(IReadOnlyDictionary<string, string>? defaults)
    {
        var d = defaults ?? new Dictionary<string, string>();
        foreach (var (ldap, current) in Fields().ToList())
        {
            var next = d.TryGetValue(ldap, out var v) ? v : string.Empty;
            var last = _applied.TryGetValue(ldap, out var a) ? a : string.Empty;
            if (string.Equals(current, last, StringComparison.Ordinal)) Set(ldap, next);
            _applied[ldap] = next;
        }
        var country = CountryFrom(d);
        var lastCountry = _applied.TryGetValue("c", out var lc) ? lc : string.Empty;
        if (string.Equals(SelectedCountry.Alpha2, lastCountry, StringComparison.OrdinalIgnoreCase)) SelectedCountry = country;
        _applied["c"] = country.Alpha2;
    }

    /// <summary>Clears every field and row.</summary>
    public void Clear() => Load(new Dictionary<string, string>(), extrasAsRows: false);
}
