using System.Net;
using System.Security;
using System.Text;

namespace ApimLocal.Expressions;

/// <summary>
/// APIM policy documents aren't strictly valid XML: the portal accepts raw <c>&lt;</c>,
/// <c>&amp;&amp;</c>, and nested double quotes inside expressions, for example
/// <c>condition="@(context.Variables.GetValueOrDefault&lt;string&gt;("x") == "y")"</c>.
/// This preprocessor finds each expression that starts an attribute value or element text,
/// finds its matching close bracket with a small C# lexer, and XML-escapes the body so the
/// document parses with <see cref="System.Xml.Linq.XDocument"/>.
/// </summary>
public static class ExpressionPreprocessor
{
    public static string Process(string text)
    {
        var sb = new StringBuilder(text.Length + 64);
        var i = 0;
        while (i < text.Length)
        {
            // Copy XML comments through untouched.
            if (string.CompareOrdinal(text, i, "<!--", 0, 4) == 0)
            {
                var endComment = text.IndexOf("-->", i + 4, StringComparison.Ordinal);
                var stop = endComment < 0 ? text.Length : endComment + 3;
                sb.Append(text, i, stop - i);
                i = stop;
                continue;
            }

            if (text[i] == '@' && i + 1 < text.Length && (text[i + 1] == '(' || text[i + 1] == '{') && StartsValue(text, i))
            {
                var close = FindMatchingClose(text, i + 1);
                if (close > 0)
                {
                    var inner = text.Substring(i + 2, close - i - 2);
                    var decoded = WebUtility.HtmlDecode(inner);
                    sb.Append('@').Append(text[i + 1]).Append(SecurityElement.Escape(decoded)).Append(text[close]);
                    i = close + 1;
                    continue;
                }
            }

            sb.Append(text[i]);
            i++;
        }
        return sb.ToString();
    }

    /// <summary>True when the '@' at <paramref name="at"/> begins an attribute value or element text.</summary>
    private static bool StartsValue(string text, int at)
    {
        var j = at - 1;
        while (j >= 0 && char.IsWhiteSpace(text[j])) j--;
        if (j < 0) return false;
        if (text[j] == '>') return true;
        if (text[j] != '"' && text[j] != '\'') return false;
        j--;
        while (j >= 0 && char.IsWhiteSpace(text[j])) j--;
        return j >= 0 && text[j] == '=';
    }

    private static int FindMatchingClose(string text, int openIndex)
    {
        var depth = 0;
        var j = openIndex;
        while (j < text.Length)
        {
            var c = text[j];
            switch (c)
            {
                case '"':
                    j = SkipString(text, j);
                    if (j < 0) return -1;
                    break;
                case '\'':
                    j = SkipCharLiteral(text, j);
                    if (j < 0) return -1;
                    break;
                case '/' when j + 1 < text.Length && text[j + 1] == '/':
                    j = text.IndexOf('\n', j);
                    if (j < 0) return -1;
                    break;
                case '/' when j + 1 < text.Length && text[j + 1] == '*':
                    j = text.IndexOf("*/", j + 2, StringComparison.Ordinal);
                    if (j < 0) return -1;
                    j++;
                    break;
                case '(' or '{' or '[':
                    depth++;
                    break;
                case ')' or '}' or ']':
                    depth--;
                    if (depth == 0) return j;
                    break;
            }
            j++;
        }
        return -1;
    }

    /// <summary>Returns the index of the closing quote of the string starting at <paramref name="quote"/>.</summary>
    private static int SkipString(string text, int quote)
    {
        var verbatim = (quote >= 1 && text[quote - 1] == '@') || (quote >= 2 && text[quote - 1] == '$' && text[quote - 2] == '@');
        var j = quote + 1;
        while (j < text.Length)
        {
            if (verbatim)
            {
                if (text[j] == '"')
                {
                    if (j + 1 < text.Length && text[j + 1] == '"') { j += 2; continue; }
                    return j;
                }
            }
            else
            {
                if (text[j] == '\\') { j += 2; continue; }
                if (text[j] == '"') return j;
            }
            j++;
        }
        return -1;
    }

    private static int SkipCharLiteral(string text, int quote)
    {
        var j = quote + 1;
        while (j < text.Length)
        {
            if (text[j] == '\\') { j += 2; continue; }
            if (text[j] == '\'') return j;
            j++;
        }
        return -1;
    }
}
