using System.Text.Json;
using Aspire.Hosting;
using Xunit;

namespace ApimLocal.Aspire.Tests;

public sealed class CommandResultTests
{
    private static (bool, int, JsonElement?) Response(string json, int status = 200)
        => (status < 400, status, JsonDocument.Parse(json).RootElement.Clone());

    [Fact]
    public void Reload_succeeds_without_errors()
    {
        var result = ApimLocalCommands.ReloadResult(Response("""{"reloaded":true,"errors":[]}"""));
        Assert.True(result.Success);
    }

    [Fact]
    public void Reload_reports_the_first_error_and_returns_them_all()
    {
        var result = ApimLocalCommands.ReloadResult(Response("""{"reloaded":false,"errors":["apis/a/policy.xml:3: bad","apis/b/policy.xml:9: worse"]}"""));
        Assert.False(result.Success);
        Assert.Equal("apis/a/policy.xml:3: bad (and 1 more)", result.Message);
        Assert.Contains("apis/b/policy.xml:9: worse", result.Data!.Value);
    }

    [Fact]
    public void Reset_reports_the_count()
        => Assert.Equal("Reset 3 rate-limit counters.", ApimLocalCommands.ResetResult(Response("""{"reset":3}""")).Message);

    [Fact]
    public void Error_status_fails()
        => Assert.False(ApimLocalCommands.ResetResult(Response("{}", 401)).Success);

    [Fact]
    public void Minted_token_is_the_result()
    {
        var result = ApimLocalCommands.TokenResult(Response("""{"access_token":"a.b.c"}"""), "dev", ["reader", "writer"]);
        Assert.True(result.Success);
        Assert.Equal("a.b.c", result.Data!.Value);
        Assert.Contains("for dev with roles reader, writer", result.Message);
    }

    [Fact]
    public void A_failure_reports_the_gateways_own_message()
    {
        var result = ApimLocalCommands.TokenResult(Response("""{"message":"Add a jwt-signing-key named value."}""", 404), "dev", []);
        Assert.False(result.Success);
        Assert.Equal("Add a jwt-signing-key named value.", result.Message);
    }

    [Fact]
    public void Turning_on_a_policy_the_settings_file_turns_off_fails()
        => Assert.False(ApimLocalCommands.ToggleResult(Response("""{"disabled":[]}"""), "validate-jwt", "on", ["validate-jwt"]).Success);

    [Fact]
    public void Toggle_result_includes_policies_disabled_in_settings_without_duplicates()
    {
        var result = ApimLocalCommands.ToggleResult(
            Response("""{"disabled":["runtime-policy","shared-policy"]}"""),
            "runtime-policy",
            "off",
            ["settings-policy", "SHARED-POLICY"]);

        Assert.True(result.Success);
        Assert.Equal("runtime-policy is off. Turned off now: runtime-policy, shared-policy, settings-policy.", result.Message);
    }

    [Fact]
    public void Toggling_lists_the_policies_the_settings_file_turns_off_too()
    {
        var result = ApimLocalCommands.ToggleResult(Response("""{"disabled":["cors"]}"""), "rate-limit", "on", ["validate-jwt", "cors"]);
        Assert.Equal("rate-limit is on. Turned off now: cors, validate-jwt.", result.Message);
    }

    [Fact]
    public void Operation_options_name_the_api_and_operation()
    {
        var config = JsonDocument.Parse("""
            {"apis":[{"id":"shop;rev=2","displayName":"Shop","route":"/shop","revision":"2","isCurrent":false,
              "operations":[{"id":"get-order","method":"GET","urlTemplate":"/orders/{orderId}"}]}]}
            """).RootElement;
        var option = Assert.Single(ApimLocalCommands.OperationOptions(config));
        Assert.Equal("shop;rev=2/get-order", option.Key);
        Assert.Equal("GET /shop/orders/{orderId} (Shop, revision 2)", option.Value);
        Assert.Equal(("shop;rev=2", "get-order"), ApimLocalCommands.SplitOperation(option.Key));
    }

    [Theory]
    [InlineData("get-order")]
    [InlineData("shop/")]
    [InlineData("a/b/c")]
    public void An_operation_needs_an_api_and_a_name(string value) => Assert.Null(ApimLocalCommands.SplitOperation(value));

    [Fact]
    public void Effective_policy_drops_the_source_attributes()
        => Assert.Equal("<policies>\n  <inbound />\n</policies>", ApimLocalCommands.WithoutSources("<policies __source=\"policy.xml:1\">\n  <inbound __source=\"policy.xml:2\" />\n</policies>"));
}
