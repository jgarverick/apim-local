using ApimLocal.Configuration;
using Xunit;

namespace ApimLocal.Tests;

public sealed class UrlTemplateMatcherTests
{
    [Fact]
    public void Template_parameters_are_captured_and_unescaped_case_insensitively()
    {
        var matcher = new UrlTemplateMatcher("/Orders/{id}/items/{item}");

        Assert.True(matcher.TryMatch("/orders/42/ITEMS/a%20b", out var parameters));
        Assert.Equal("42", parameters["id"]);
        Assert.Equal("a b", parameters["ITEM"]);
    }

    [Theory]
    [InlineData("/orders/42/items")]
    [InlineData("/orders//items/1")]
    [InlineData("/other/42/items/1")]
    [InlineData("/orders/42/items/1/extra")]
    public void Paths_that_do_not_fit_the_template_do_not_match(string path)
    {
        Assert.False(new UrlTemplateMatcher("/orders/{id}/items/{item}").TryMatch(path, out _));
    }

    [Fact]
    public void A_trailing_slash_and_a_missing_leading_slash_are_tolerated()
    {
        var matcher = new UrlTemplateMatcher("orders/{id}/");

        Assert.True(matcher.TryMatch("/orders/7", out var parameters));
        Assert.Equal("7", parameters["id"]);
        Assert.True(matcher.TryMatch("/orders/7/", out _));
    }

    [Fact]
    public void The_query_part_of_a_template_is_ignored()
    {
        Assert.True(new UrlTemplateMatcher("/orders/{id}?expand={expand}").TryMatch("/orders/1", out var parameters));
        Assert.Equal("1", parameters["id"]);
        Assert.False(parameters.ContainsKey("expand"));
    }

    [Fact]
    public void A_wildcard_parameter_captures_the_rest_of_the_path()
    {
        var matcher = new UrlTemplateMatcher("/files/{*rest}");

        Assert.True(matcher.TryMatch("/files/a/b/c.txt", out var parameters));
        Assert.Equal("a/b/c.txt", parameters["rest"]);
    }

    [Fact]
    public void A_trailing_star_matches_the_path_itself_and_everything_below_it()
    {
        var matcher = new UrlTemplateMatcher("/api/*");

        Assert.True(matcher.TryMatch("/api", out _));
        Assert.True(matcher.TryMatch("/api/x/y", out _));
        Assert.False(matcher.TryMatch("/apix", out _));
    }

    [Fact]
    public void Regex_metacharacters_in_a_template_are_matched_literally()
    {
        var matcher = new UrlTemplateMatcher("/v1.0/items+{id}");

        Assert.True(matcher.TryMatch("/v1.0/items+5", out _));
        Assert.False(matcher.TryMatch("/v1x0/items+5", out _));
    }

    [Fact]
    public void More_literal_text_is_more_specific_and_fewer_parameters_break_ties()
    {
        var literal = new UrlTemplateMatcher("/orders/recent");
        var parameter = new UrlTemplateMatcher("/orders/{id}");
        var wildcard = new UrlTemplateMatcher("/orders/{*rest}");
        var twoParameters = new UrlTemplateMatcher("/orders/{a}/{b}");
        var oneParameter = new UrlTemplateMatcher("/orders/{a}/items");

        Assert.True(literal.Specificity > parameter.Specificity);
        Assert.True(oneParameter.Specificity > twoParameters.Specificity);
        Assert.Equal(parameter.Specificity, wildcard.Specificity);
    }
}
