using System.Text.Json.Serialization;

namespace PreviewClone.Core.Abstractions.Forms;

/// <summary>The well-known <see cref="PersonalInfoProfile"/> keys used by AutoFill (custom entries use <see cref="CustomPrefix"/>).</summary>
public static class PersonalInfoKeys
{
    /// <summary>Given (first) name.</summary>
    public const string GivenName = "givenName";

    /// <summary>Middle name(s).</summary>
    public const string MiddleName = "middleName";

    /// <summary>Family name (surname).</summary>
    public const string FamilyName = "familyName";

    /// <summary>The full name (given, middle, family).</summary>
    public const string FullName = "fullName";

    /// <summary>E-mail address.</summary>
    public const string Email = "email";

    /// <summary>Phone number.</summary>
    public const string Phone = "phone";

    /// <summary>First address line (street and number).</summary>
    public const string AddressLine1 = "addressLine1";

    /// <summary>Second address line (apartment, suite, c/o).</summary>
    public const string AddressLine2 = "addressLine2";

    /// <summary>City / town.</summary>
    public const string City = "city";

    /// <summary>State / province / region.</summary>
    public const string Region = "region";

    /// <summary>Postal / ZIP code.</summary>
    public const string PostalCode = "postalCode";

    /// <summary>Country.</summary>
    public const string Country = "country";

    /// <summary>Date of birth.</summary>
    public const string DateOfBirth = "dateOfBirth";

    /// <summary>Company / organisation.</summary>
    public const string Company = "company";

    /// <summary>The prefix of custom keys (<c>custom:&lt;name&gt;</c>).</summary>
    public const string CustomPrefix = "custom:";

    /// <summary>Gets every well-known key in AutoFill tie-break order.</summary>
    public static IReadOnlyList<string> All { get; } =
        [GivenName, MiddleName, FamilyName, FullName, Email, Phone, AddressLine1, AddressLine2, City, Region, PostalCode, Country, DateOfBirth, Company];
}

/// <summary>
/// The user's personal information for AutoFill (Settings › General › "Personal information"). Stored on the device only,
/// DPAPI-protected by <see cref="IPersonalInfoStore"/>, never synced. Immutable; use <c>with</c>.
/// </summary>
public sealed record PersonalInfoProfile
{
    private readonly IReadOnlyDictionary<string, string> _custom = new Dictionary<string, string>();

    /// <summary>Gets an empty profile.</summary>
    public static PersonalInfoProfile Empty { get; } = new();

    /// <summary>Gets the given (first) name.</summary>
    public string? GivenName { get; init; }

    /// <summary>Gets the middle name(s).</summary>
    public string? MiddleName { get; init; }

    /// <summary>Gets the family name.</summary>
    public string? FamilyName { get; init; }

    /// <summary>Gets the e-mail address.</summary>
    public string? Email { get; init; }

    /// <summary>Gets the phone number.</summary>
    public string? Phone { get; init; }

    /// <summary>Gets the first address line.</summary>
    public string? AddressLine1 { get; init; }

    /// <summary>Gets the second address line.</summary>
    public string? AddressLine2 { get; init; }

    /// <summary>Gets the city.</summary>
    public string? City { get; init; }

    /// <summary>Gets the state / province / region.</summary>
    public string? Region { get; init; }

    /// <summary>Gets the postal code.</summary>
    public string? PostalCode { get; init; }

    /// <summary>Gets the country.</summary>
    public string? Country { get; init; }

    /// <summary>Gets the date of birth.</summary>
    public DateOnly? DateOfBirth { get; init; }

    /// <summary>Gets the company.</summary>
    public string? Company { get; init; }

    /// <summary>
    /// Gets user-defined entries (label → value), matched by exact label and addressed as <c>custom:&lt;label&gt;</c>. Never
    /// <see langword="null"/>: initialising it with <see langword="null"/> (e.g. JSON <c>"custom": null</c>) gives an empty map.
    /// </summary>
    public IReadOnlyDictionary<string, string> Custom
    {
        get => _custom;
        init => _custom = value ?? new Dictionary<string, string>();
    }

    /// <summary>Gets the full name: given, middle and family names joined by spaces (null when all are blank).</summary>
    [JsonIgnore]
    public string? FullName
    {
        get
        {
            var parts = new[] { GivenName, MiddleName, FamilyName }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()).ToArray();
            return parts.Length == 0 ? null : string.Join(' ', parts);
        }
    }

    /// <summary>Gets a value indicating whether no field holds a value.</summary>
    [JsonIgnore]
    public bool IsEmpty => PersonalInfoKeys.All.All(k => GetRawValue(k) is null) && Custom.Count == 0;

    /// <summary>
    /// Returns the raw text of a key (<see cref="DateOfBirth"/> as ISO <c>yyyy-MM-dd</c>; use <c>AutoFillMatcher.GetValue</c>
    /// for culture formatting), or <see langword="null"/> when blank or unknown.
    /// </summary>
    /// <param name="key">A <see cref="PersonalInfoKeys"/> key or <c>custom:&lt;label&gt;</c>.</param>
    /// <returns>The value.</returns>
    public string? GetRawValue(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var value = key switch
        {
            PersonalInfoKeys.GivenName => GivenName,
            PersonalInfoKeys.MiddleName => MiddleName,
            PersonalInfoKeys.FamilyName => FamilyName,
            PersonalInfoKeys.FullName => FullName,
            PersonalInfoKeys.Email => Email,
            PersonalInfoKeys.Phone => Phone,
            PersonalInfoKeys.AddressLine1 => AddressLine1,
            PersonalInfoKeys.AddressLine2 => AddressLine2,
            PersonalInfoKeys.City => City,
            PersonalInfoKeys.Region => Region,
            PersonalInfoKeys.PostalCode => PostalCode,
            PersonalInfoKeys.Country => Country,
            PersonalInfoKeys.DateOfBirth => DateOfBirth?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            PersonalInfoKeys.Company => Company,
            _ when key.StartsWith(PersonalInfoKeys.CustomPrefix, StringComparison.Ordinal)
                => Custom.TryGetValue(key[PersonalInfoKeys.CustomPrefix.Length..], out var custom) ? custom : null,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

/// <summary>Loads and saves the <see cref="PersonalInfoProfile"/> (DPAPI CurrentUser-protected file, atomic writes, never synced).</summary>
public interface IPersonalInfoStore
{
    /// <summary>Loads the profile (empty when none is stored or the file cannot be decrypted).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The profile.</returns>
    Task<PersonalInfoProfile> LoadAsync(CancellationToken ct = default);

    /// <summary>Saves the profile.</summary>
    /// <param name="profile">The profile.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when written.</returns>
    Task SaveAsync(PersonalInfoProfile profile, CancellationToken ct = default);

    /// <summary>Deletes the stored profile.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when deleted.</returns>
    Task DeleteAsync(CancellationToken ct = default);
}

/// <summary>An AutoFill suggestion for one field.</summary>
/// <param name="FieldId">The field (AcroForm fully qualified name or <see cref="VirtualFormField.Id"/> as text).</param>
/// <param name="ProfileKey">The matched <see cref="PersonalInfoKeys"/> key.</param>
/// <param name="Value">The value to fill (formatted for the culture / label hint).</param>
/// <param name="Score">The match score in [0, 1].</param>
public sealed record FormFieldSuggestion(string FieldId, string ProfileKey, string Value, double Score);

/// <summary>A field offered to AutoFill: its id and the label texts that describe it.</summary>
/// <param name="FieldId">The field id.</param>
/// <param name="Label">The primary label (nearby text, AcroForm tooltip <c>/TU</c>), or <see langword="null"/>.</param>
/// <param name="AlternateLabel">A secondary label (the AcroForm field name), or <see langword="null"/>.</param>
public sealed record AutoFillField(string FieldId, string? Label, string? AlternateLabel = null);
