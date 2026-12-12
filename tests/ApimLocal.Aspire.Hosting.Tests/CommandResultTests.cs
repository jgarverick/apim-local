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
}
