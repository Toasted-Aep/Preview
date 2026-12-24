using System.Globalization;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Forms;

namespace PreviewClone.Core.Tests.M3;

public sealed class AutoFillMatcherTests
{
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    // Fake data only.
    private static readonly PersonalInfoProfile Profile = new()
    {
        GivenName = "Alex",
        FamilyName = "Sample",
        Email = "alex.sample@example.com",
        Phone = "+1 555 0100",
        AddressLine1 = "1 Example Street",
        City = "Testville",
        PostalCode = "00001",
        Country = "Exampleland",
        DateOfBirth = new DateOnly(1990, 3, 7),
        Company = "Example Ltd",
        Custom = new Dictionary<string, string> { ["Membership number"] = "M-0001" },
    };

    [Theory]
    [InlineData("First name", PersonalInfoKeys.GivenName)]
    [InlineData("Last Name / Surname", PersonalInfoKeys.FamilyName)]
    [InlineData("E-mail address", PersonalInfoKeys.Email)]
    [InlineData("Name", PersonalInfoKeys.FullName)]
    [InlineData("Company name", PersonalInfoKeys.Company)]
    [InlineData("txtLastName", PersonalInfoKeys.FamilyName)]
    [InlineData("zip_code", PersonalInfoKeys.PostalCode)]
    [InlineData("Date of birth (MM/DD/YYYY)", PersonalInfoKeys.DateOfBirth)]
    [InlineData("Vorname", PersonalInfoKeys.GivenName)]
    [InlineData("Straße und Hausnummer", PersonalInfoKeys.AddressLine1)]
    [InlineData("PLZ", PersonalInfoKeys.PostalCode)]
    [InlineData("Stadt", PersonalInfoKeys.City)]
    [InlineData("Nom de famille", PersonalInfoKeys.FamilyName)]
    [InlineData("Prénom", PersonalInfoKeys.GivenName)]
    [InlineData("Código postal", PersonalInfoKeys.PostalCode)]
    [InlineData("Nombre completo", PersonalInfoKeys.FullName)]
    [InlineData("Data di nascita", PersonalInfoKeys.DateOfBirth)]
    [InlineData("Geboortedatum", PersonalInfoKeys.DateOfBirth)]
    [InlineData("Telemóvel", PersonalInfoKeys.Phone)]
    [InlineData("Doğum tarihi", PersonalInfoKeys.DateOfBirth)]
    [InlineData("Ad Soyad", PersonalInfoKeys.FullName)]
    [InlineData("Şehir", PersonalInfoKeys.City)]
    public void Match_MapsMultilingualLabelsToProfileKeys(string label, string expected)
    {
        var match = AutoFillMatcher.Match(label);

        Assert.NotNull(match);
        Assert.Equal(expected, match.Value.Key);
        Assert.True(match.Value.Score >= AutoFillMatcher.DefaultThreshold, $"{label}: {match.Value.Score}");
    }

    [Theory]
    [InlineData("Adress", PersonalInfoKeys.AddressLine1, 0.85)]
    [InlineData("Mobiltelefonnummer", PersonalInfoKeys.Phone, 0.8)]
    public void Match_ToleratesTyposAndCompounds(string label, string expected, double score)
    {
        var match = AutoFillMatcher.Match(label)!.Value;

        Assert.Equal(expected, match.Key);
        TestSupport.Near(score, match.Score, 1e-9);
    }

    [Fact]
    public void Match_ReturnsNullForUnrelatedLabels()
    {
        Assert.Null(AutoFillMatcher.Match("Comments"));
        Assert.Null(AutoFillMatcher.Match("   "));
        Assert.Empty(AutoFillMatcher.Rank(null));
    }

    [Theory]
    [InlineData("Emergency contact name")]
    [InlineData("Father's name")]
    [InlineData("Parent/Guardian name")]
    [InlineData("Witness name")]
    [InlineData("Reference name")]
    [InlineData("Spouse's date of birth")]
    [InlineData("Child's date of birth")]
    [InlineData("Emergency contact phone")]
    [InlineData("Doctor's phone")]
    [InlineData("Previous address")]
    [InlineData("Mother's maiden name")]
    [InlineData("Name des Ehepartners")]
    [InlineData("Geburtsdatum des Kindes")]
    [InlineData("Téléphone du médecin")]
    [InlineData("Nombre del padre")]
    [InlineData("Naam van de werkgever")]
    [InlineData("Acil durum telefonu")]
    public void Suggest_NeverFillsTheUsersOwnDataIntoFieldsAboutSomeoneElse(string label)
    {
        foreach (var match in AutoFillMatcher.Rank(label).Where(m => m.Key != PersonalInfoKeys.Company))
        {
            Assert.True(match.Score < AutoFillMatcher.DefaultThreshold, $"{label}: {match.Key} {match.Score:F3}");
        }
    }

    [Fact]
    public void Qualifiers_InsideTheMatchedPhrase_DoNotVetoIt()
        => Assert.Equal(PersonalInfoKeys.Company, AutoFillMatcher.Match("Name of employer")!.Value.Key);

    [Fact]
    public void Tokenize_SplitsCamelCaseDigitsAndFoldsDiacritics()
    {
        Assert.Equal(["first", "name", "2"], AutoFillMatcher.Tokenize("firstName2"));
        Assert.Equal(["strasse"], AutoFillMatcher.Tokenize("Straße"));
        Assert.Equal(["e", "posta", "adresi"], AutoFillMatcher.Tokenize("E-posta adresi:"));
    }

    [Theory]
    [InlineData("de-DE", null, "07.03.1990")]
    [InlineData("en-US", null, "3/7/1990")]
    [InlineData("en-US", "Geburtsdatum (TT.MM.JJJJ)", "07.03.1990")]
    [InlineData("en-US", "Date de naissance (jj/mm/aaaa)", "07/03/1990")]
    [InlineData("de-DE", "DOB (MM/DD/YYYY)", "03/07/1990")]
    [InlineData("de-DE", "Fecha AAAA-MM-JJ", "1990-03-07")]
    public void FormatDate_UsesTheLabelHintElseTheCulture(string culture, string? hint, string expected)
        => Assert.Equal(expected, AutoFillMatcher.FormatDate(new DateOnly(1990, 3, 7), CultureInfo.GetCultureInfo(culture), hint));

    [Fact]
    public void Suggest_FillsFromTheProfileAndSkipsMissingValues()
    {
        var first = AutoFillMatcher.Suggest(new AutoFillField("f1", "First name"), Profile, Us);
        Assert.Equal(new FormFieldSuggestion("f1", PersonalInfoKeys.GivenName, "Alex", 1), first);

        Assert.Null(AutoFillMatcher.Suggest(new AutoFillField("f2", "Middle name"), Profile, Us));
        Assert.Equal("07.03.1990", AutoFillMatcher.Suggest(new AutoFillField("f3", "Geburtsdatum"), Profile, German)!.Value);
        Assert.Equal("Alex Sample", AutoFillMatcher.Suggest(new AutoFillField("f4", null, "fullName"), Profile, Us)!.Value);
    }

    [Fact]
    public void Suggest_PrefersCustomEntriesWithTheExactLabel()
    {
        var s = AutoFillMatcher.Suggest(new AutoFillField("m", "Membership Number:"), Profile, Us)!;

        Assert.Equal(PersonalInfoKeys.CustomPrefix + "Membership number", s.ProfileKey);
        Assert.Equal("M-0001", s.Value);
    }

    [Fact]
    public void SuggestAll_OmitsUnmatchedFieldsAndKeepsOrder()
    {
        AutoFillField[] fields = [new("a", "Comments"), new("b", "E-mail"), new("c", "Ville"), new("d", "Signature")];

        var all = AutoFillMatcher.SuggestAll(fields, Profile, Us);

        Assert.Equal(["b", "c"], all.Select(s => s.FieldId));
        Assert.Equal("Testville", all[1].Value);
    }

    [Fact]
    public void Levenshtein_CountsEdits()
    {
        Assert.Equal(3, AutoFillMatcher.Levenshtein("kitten", "sitting"));
        Assert.Equal(0, AutoFillMatcher.Levenshtein("same", "same"));
        Assert.Equal(4, AutoFillMatcher.Levenshtein(string.Empty, "four"));
    }

    [Fact]
    public void KeywordTable_CoversEveryKeyInEightLanguages()
    {
        foreach (var key in PersonalInfoKeys.All)
        {
            var languages = AutoFillKeywords.Table[key];
            foreach (var lang in new[] { "en", "de", "fr", "es", "it", "nl", "pt", "tr" })
            {
                Assert.True(languages[lang].Count > 0, $"{key} has no {lang} keyword");
            }
        }
    }
}
