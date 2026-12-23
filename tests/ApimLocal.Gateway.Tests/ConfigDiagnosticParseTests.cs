using ApimLocal.Configuration;
using Xunit;

namespace ApimLocal.Tests;

public sealed class ConfigDiagnosticParseTests
{
    [Fact]
    public void Parse_extracts_file_line_and_message_from_section_and_policy_location()
    {
        var d = ConfigDiagnostic.Parse("apis/shop/policy.xml:17 > inbound > set-header: unsupported policy", "warning");

        Assert.Equal("apis/shop/policy.xml", d.File);
        Assert.Equal(17, d.Line);
        Assert.Equal("unsupported policy", d.Message);
        Assert.Equal("warning", d.Severity);
    }

    [Fact]
    public void Parse_keeps_a_windows_drive_letter_in_the_file()
    {
        var d = ConfigDiagnostic.Parse(@"C:\workspace\apis\shop\policy.xml:17: bad", "error");

        Assert.Equal(@"C:\workspace\apis\shop\policy.xml", d.File);
        Assert.Equal(17, d.Line);
        Assert.Equal("bad", d.Message);
    }

    [Fact]
    public void Parse_allows_a_location_without_a_line()
    {
        var d = ConfigDiagnostic.Parse("apim-local.yaml: unknown key", "error");

        Assert.Equal("apim-local.yaml", d.File);
        Assert.Null(d.Line);
        Assert.Equal("unknown key", d.Message);
    }

    [Theory]
    [InlineData("Named value 'x' is not defined: check the spelling")]
    [InlineData("something went wrong")]
    public void Parse_leaves_text_without_a_file_location_unparsed(string text)
    {
        var d = ConfigDiagnostic.Parse(text, "error");

        Assert.Null(d.File);
        Assert.Null(d.Line);
        Assert.Equal(text, d.Message);
        Assert.Equal(text, d.Text);
    }
}
