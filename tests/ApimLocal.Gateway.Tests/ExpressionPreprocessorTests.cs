using System.Xml.Linq;
using ApimLocal.Expressions;
using Xunit;

namespace ApimLocal.Tests;

public sealed class ExpressionPreprocessorTests
{
    [Fact]
    public void Attribute_expression_with_raw_quotes_and_angle_brackets_becomes_valid_xml()
    {
        const string expression = "@(context.Variables.GetValueOrDefault<string>(\"x\") == \"y\" && 1 < 2)";
        var xml = ExpressionPreprocessor.Process($"<when condition=\"{expression}\" />");

        var document = XDocument.Parse(xml);
        Assert.Equal(expression, (string?)document.Root!.Attribute("condition"));
    }

    [Fact]
    public void Element_text_block_expression_becomes_valid_xml()
    {
        const string expression = "@{ var a = \"}\"; return a + '{'; }";
        var xml = ExpressionPreprocessor.Process($"<set-body>{expression}</set-body>");

        Assert.Equal(expression, XDocument.Parse(xml).Root!.Value);
    }

    [Fact]
    public void Verbatim_strings_and_comments_do_not_end_the_expression_early()
    {
        const string expression = "@(\"\"\"\" + @\"a\"\"b)\" /* ) */ + \"c\")";
        var xml = ExpressionPreprocessor.Process($"<set-variable value=\"{expression}\" />");

        Assert.Equal(expression, (string?)XDocument.Parse(xml).Root!.Attribute("value"));
    }

    [Fact]
    public void Expressions_inside_xml_comments_and_plain_text_are_left_alone()
    {
        const string text = "<policies><!-- <x a=\"@(1 < 2)\" /> --><y>mail@(example)</y></policies>";

        Assert.Equal(text, ExpressionPreprocessor.Process(text));
    }

    [Fact]
    public void Already_escaped_expression_is_not_double_escaped()
    {
        var xml = ExpressionPreprocessor.Process("<when condition=\"@(1 &lt; 2 &amp;&amp; 3 &gt; 2)\" />");

        Assert.Equal("@(1 < 2 && 3 > 2)", (string?)XDocument.Parse(xml).Root!.Attribute("condition"));
    }

    [Fact]
    public void Unterminated_expression_is_returned_unchanged()
    {
        const string text = "<when condition=\"@(1 < 2\" />";

        Assert.Equal(text, ExpressionPreprocessor.Process(text));
    }
}
