using System.Globalization;
using PreviewClone.Core.Vision;

namespace PreviewClone.Core.Tests.M3;

public sealed class DataDetectorTests
{
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    [Fact]
    public void Url_TrailingPunctuationIsTrimmedAndRangeIndexesTheSource()
    {
        const string text = "Visit https://example.com/docs, then call.";

        var d = Assert.Single(DataDetector.Detect(text, Us));

        Assert.Equal(DataDetectionKind.Url, d.Kind);
        Assert.Equal("https://example.com/docs", d.Value);
        Assert.Equal(d.Text, text.Substring(d.Start, d.Length));
    }

    [Fact]
    public void Url_WwwAndBareDomainsGetAnHttpsScheme()
    {
        var found = DataDetector.Detect("see www.example.org. or example.com/help", Us);

        Assert.Equal(["https://www.example.org", "https://example.com/help"], found.Select(d => d.Value));
    }

    [Fact]
    public void Email_WinsOverTheDomainInside()
    {
        var d = Assert.Single(DataDetector.Detect("Mail jane.doe@example.com today", Us));

        Assert.Equal(DataDetectionKind.Email, d.Kind);
        Assert.Equal("jane.doe@example.com", d.Value);
    }

    [Theory]
    [InlineData("Call +49 30 1234567 now", "+49301234567")]
    [InlineData("Tel. 030 1234 5678", "03012345678")]
    [InlineData("Phone: (555) 123-4567", "5551234567")]
    [InlineData("Ring 0044 20 7946 0958", "+442079460958")]
    [InlineData("Toll-free 1-800-555-0199", "18005550199")]
    [InlineData("London +44 (0)20 7946 0958", "+4402079460958")]
    [InlineData("Serial no. of the router: none; phone 020 7946 0958", "02079460958")]
    public void Phone_IsDetectedAndNormalised(string text, string expected)
    {
        var d = Assert.Single(DataDetector.Detect(text, Us));

        Assert.Equal(DataDetectionKind.PhoneNumber, d.Kind);
        Assert.Equal(expected, d.Value);
    }

    [Theory]
    [InlineData("Invoice 12345678")]
    [InlineData("Due 31/02/2025")]
    [InlineData("Version 1.2.3")]
    [InlineData("ISBN 978-3-16-148410-0")]
    [InlineData("Total 1.234.567,89 EUR")]
    [InlineData("Build 10.0.26100.1")]
    [InlineData("Serial 1234-5678-9012")]
    [InlineData("Order no. 555 123 4567")]
    public void NonPhones_AreIgnored(string text)
        => Assert.DoesNotContain(DataDetector.Detect(text, Us), d => d.Kind == DataDetectionKind.PhoneNumber);

    [Fact]
    public void Dates_AmbiguousNumericFollowTheCulture()
    {
        Assert.Equal("2025-03-04", Assert.Single(DataDetector.Detect("on 03/04/2025", Us)).Value);
        Assert.Equal("2025-04-03", Assert.Single(DataDetector.Detect("am 03.04.2025", German)).Value);
        Assert.Equal("2024-12-25", Assert.Single(DataDetector.Detect("on 25/12/2024", Us)).Value);
        Assert.Equal(new DateOnly(2025, 3, 14), Assert.Single(DataDetector.Detect("Due 2025-03-14.", Us)).Date);
    }

    [Theory]
    [InlineData("am 3. März 2025", "2025-03-03")]
    [InlineData("le 12 août 2024", "2024-08-12")]
    [InlineData("el 12 de marzo de 2025", "2025-03-12")]
    [InlineData("il 7 settembre 2023", "2023-09-07")]
    [InlineData("op 1 mei 2022", "2022-05-01")]
    [InlineData("em 9 de dezembro de 2021", "2021-12-09")]
    [InlineData("5 Mayıs 2023 tarihinde", "2023-05-05")]
    [InlineData("on March 5, 2025", "2025-03-05")]
    [InlineData("on 21st Sept 2020", "2020-09-21")]
    public void Dates_WithMonthNamesInEightLanguages(string text, string expected)
    {
        var d = Assert.Single(DataDetector.Detect(text, Us));

        Assert.Equal(DataDetectionKind.Date, d.Kind);
        Assert.Equal(expected, d.Value);
    }

    [Fact]
    public void Iban_RequiresAValidChecksum()
    {
        var valid = Assert.Single(DataDetector.Detect("IBAN: DE89 3704 0044 0532 0130 00 please", Us));
        Assert.Equal(DataDetectionKind.Iban, valid.Kind);
        Assert.Equal("DE89370400440532013000", valid.Value);

        Assert.Empty(DataDetector.Detect("IBAN: DE88 3704 0044 0532 0130 00", Us));
        Assert.True(DataDetector.IsValidIban("GB82 WEST 1234 5698 7654 32"));
        Assert.False(DataDetector.IsValidIban("GB82 WEST 1234 5698 7654 33"));
    }

    [Fact]
    public void Mixed_TextYieldsSortedNonOverlappingDetections()
    {
        const string text = "Call 030 1234567 on 12.03.2025 or write to info@example.org (see https://example.org).";

        var found = DataDetector.Detect(text, German);

        Assert.Equal(
            [DataDetectionKind.PhoneNumber, DataDetectionKind.Date, DataDetectionKind.Email, DataDetectionKind.Url],
            found.Select(d => d.Kind));
        Assert.Equal("https://example.org", found[3].Value);
        for (var i = 1; i < found.Count; i++)
        {
            Assert.True(found[i - 1].End <= found[i].Start);
        }
    }
}
