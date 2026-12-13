using System.Xml.Linq;
using ApimLocal.Context;
using ApimLocal.Local;
using Newtonsoft.Json.Linq;
using Xunit;

namespace ApimLocal.Tests;

public sealed class ContextPrimitivesTests
{
    [Fact]
    public void HeaderCollection_is_case_insensitive_and_joins_values_with_commas()
    {
        var headers = new HeaderCollection();
        headers.Set("Accept", "a");
        headers.Append("accept", "b", "c");

        Assert.Equal("a,b,c", headers.GetValueOrDefault("ACCEPT"));
        Assert.Equal("fallback", headers.GetValueOrDefault("missing", "fallback"));
        Assert.Null(headers.GetValueOrDefault("missing"));
    }

    [Fact]
    public void HeaderCollection_clone_is_independent_of_the_original()
    {
        var headers = new HeaderCollection();
        headers.Set("X-One", "1");
        var clone = headers.Clone();

        clone.Set("X-Two", "2");
        Assert.True(headers.Remove("x-one"));

        Assert.False(headers.ContainsKey("X-Two"));
        Assert.Equal("1", clone.GetValueOrDefault("X-ONE"));
    }

    [Fact]
    public void VariableCollection_typed_lookup_falls_back_on_missing_or_mismatched_values()
    {
        var variables = new VariableCollection();
        variables.Set("count", 3);

        Assert.Equal(3, variables.GetValueOrDefault<int>("count"));
        Assert.Equal("none", variables.GetValueOrDefault("count", "none"));
        Assert.Equal(7, variables.GetValueOrDefault("absent", 7));
        Assert.Null(variables.GetValueOrDefault("absent"));
    }

    [Fact]
    public void VariableCollection_setting_null_removes_the_variable_but_SetNull_keeps_it()
    {
        var variables = new VariableCollection();
        variables.Set("a", "x");
        variables.Set("b", "y");

        variables.Set("a", null);
        variables.SetNull("b");

        Assert.False(variables.ContainsKey("a"));
        Assert.True(variables.ContainsKey("b"));
    }

    [Fact]
    public void MessageBody_As_consumes_the_body_unless_content_is_preserved()
    {
        var body = new MessageBody("{\"a\":1}"u8.ToArray());

        Assert.Equal(1, body.As<JObject>(preserveContent: true)["a"]!.Value<int>());
        Assert.False(body.WasConsumed);

        Assert.Equal("{\"a\":1}", body.As<string>());
        Assert.True(body.WasConsumed);
        Assert.Equal(string.Empty, body.As<string>());
    }

    [Fact]
    public void MessageBody_Replace_clears_the_consumed_flag()
    {
        var body = new MessageBody("<a/>"u8.ToArray());
        _ = body.As<XDocument>();

        body.Replace("<b/>"u8.ToArray());

        Assert.False(body.WasConsumed);
        Assert.Equal("b", body.As<XElement>(preserveContent: true).Name.LocalName);
    }

    [Fact]
    public void MessageBody_AsFormUrlEncodedContent_decodes_plus_percent_escapes_and_repeated_keys()
    {
        var body = new MessageBody("a=1&A=2&b=hello+world%21&flag&&c=x%3Dy"u8.ToArray());

        var form = body.AsFormUrlEncodedContent();

        Assert.Equal(new[] { "1", "2" }, form["a"]);
        Assert.Equal("hello world!", Assert.Single(form["b"]));
        Assert.Equal(string.Empty, Assert.Single(form["flag"]));
        Assert.Equal("x=y", Assert.Single(form["c"]));
    }

    [Fact]
    public void UiSessions_validates_only_sessions_it_created()
    {
        var sessions = new UiSessions();
        var session = sessions.Create();

        Assert.True(sessions.IsValid(session));
        Assert.False(sessions.IsValid(null));
        Assert.False(sessions.IsValid(string.Empty));
        Assert.False(sessions.IsValid(session + "x"));
        Assert.Matches("^[A-Za-z0-9_-]+$", session);
    }

    [Fact]
    public void UiSessions_caps_the_number_of_sessions_when_too_many_are_created()
    {
        var sessions = new UiSessions();
        var created = Enumerable.Range(0, 105).Select(_ => sessions.Create()).ToList();

        Assert.Equal(100, created.Count(sessions.IsValid));
    }
}
