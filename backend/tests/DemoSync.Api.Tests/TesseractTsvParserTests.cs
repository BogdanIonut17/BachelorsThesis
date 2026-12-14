using System.Globalization;
using DemoSync.Api.Services;
using Xunit;

namespace DemoSync.Api.Tests;

public class TesseractTsvParserTests
{
    private const string Header = "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext";

    private static string Row(int level, int block, int par, int line, int word, string conf, string text) =>
        $"{level}\t1\t{block}\t{par}\t{line}\t{word}\t10\t10\t50\t12\t{conf}\t{text}";

    private static string Tsv(params string[] rows) => string.Join("\r\n", [Header, .. rows]) + "\r\n";

    [Fact]
    public void Parse_JoinsWordsIntoLinesAndAveragesConfidence()
    {
        var tsv = Tsv(
            Row(1, 0, 0, 0, 0, "-1", string.Empty),
            Row(5, 1, 1, 1, 1, "96.5", "dotnet"),
            Row(5, 1, 1, 1, 2, "91.0", "build"),
            Row(5, 1, 1, 2, 1, "88", "Build"),
            Row(5, 1, 1, 2, 2, "95", "succeeded."));

        var parsed = TesseractTsvParser.Parse(tsv, 30);

        Assert.Equal("dotnet build\nBuild succeeded.", parsed.Text);
        Assert.Equal(92.625, parsed.MeanConfidence, precision: 3);
    }

    [Fact]
    public void Parse_FiltersLowConfidenceWords()
    {
        var tsv = Tsv(
            Row(5, 1, 1, 1, 1, "95", "docker"),
            Row(5, 1, 1, 1, 2, "12.3", "n0ise"),
            Row(5, 1, 1, 1, 3, "29.9", "junk"),
            Row(5, 1, 1, 1, 4, "30", "run"));

        var parsed = TesseractTsvParser.Parse(tsv, 30);

        Assert.Equal("docker run", parsed.Text);
        Assert.Equal(62.5, parsed.MeanConfidence, precision: 3);
    }

    [Fact]
    public void Parse_DropsLinesThatBecomeEmptyAfterFiltering()
    {
        var tsv = Tsv(
            Row(5, 1, 1, 1, 1, "90", "first"),
            Row(5, 1, 1, 2, 1, "5", "garbage"),
            Row(5, 1, 1, 3, 1, "90", "third"));

        Assert.Equal("first\nthird", TesseractTsvParser.Parse(tsv, 30).Text);
    }

    [Fact]
    public void Parse_IsCultureInvariant()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("ro-RO");
        try
        {
            var parsed = TesseractTsvParser.Parse(Tsv(Row(5, 1, 1, 1, 1, "91.5", "docker")), 30);

            Assert.Equal("docker", parsed.Text);
            Assert.Equal(91.5, parsed.MeanConfidence, precision: 3);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    [InlineData("level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext\r\n")]
    [InlineData("completely not tsv at all")]
    [InlineData("5\t1\t1\t1\t1\t1\t10\t10\t50\t12\tNaNx\tword")]
    [InlineData("5\t1\t1\t1\t1\t1\t10\t10")]
    [InlineData("x\t1\t1\t1\t1\t1\t10\t10\t50\t12\t90\tword")]
    public void Parse_EmptyOrMalformedOutputYieldsEmptyText(string? tsv)
    {
        var parsed = TesseractTsvParser.Parse(tsv, 30);

        Assert.Equal(string.Empty, parsed.Text);
        Assert.Equal(0, parsed.MeanConfidence);
    }

    [Fact]
    public void Parse_SkipsMalformedRowsButKeepsValidOnes()
    {
        var tsv = Tsv(
            "garbage row",
            Row(5, 1, 1, 1, 1, "90", "kept"),
            "5\t1\t1\t1\t1\t2\t10\t10\t50\t12\tabc\tbroken");

        Assert.Equal("kept", TesseractTsvParser.Parse(tsv, 30).Text);
    }

    [Fact]
    public void Parse_IgnoresNonWordLevelsAndBlankWords()
    {
        var tsv = Tsv(
            Row(4, 1, 1, 1, 0, "90", "line-level text"),
            Row(5, 1, 1, 1, 1, "90", "   "),
            Row(5, 1, 1, 1, 2, "90", "word"));

        Assert.Equal("word", TesseractTsvParser.Parse(tsv, 30).Text);
    }
}

