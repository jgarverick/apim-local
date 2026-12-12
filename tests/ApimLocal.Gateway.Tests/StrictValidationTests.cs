using ApimLocal.Configuration;
using ApimLocal.Local;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ApimLocal.Tests;

public sealed class StrictValidationTests
{
    [Fact]
    public async Task Validate_preserves_warning_source_locations()
    {
        await using var gateway = new GatewayHost();
        var policy = Path.Combine(gateway.Artifacts, "apis", "telemetry", "policy.xml");
        var lines = (await File.ReadAllLinesAsync(policy, TestContext.Current.CancellationToken)).ToList();
        var insertion = lines.FindIndex(line => line.Contains("</inbound>", StringComparison.Ordinal));
        Assert.True(insertion >= 0);
        lines.Insert(insertion, "    <set-body template=\"liquid\">literal</set-body>");
        await File.WriteAllLinesAsync(policy, lines, TestContext.Current.CancellationToken);

        var output = new StringWriter();
        Assert.Equal(0, ValidateCommand.Run(gateway.Services, output, new StringWriter()));
        Assert.Contains($"policy.xml:{insertion + 1}:", output.ToString());
        Assert.Contains("template=", output.ToString());
    }

    [Theory]
    [InlineData("Gateway:LocalSettingsPath")]
    [InlineData("Gateway:OverridesPath")]
    public async Task Validate_rejects_missing_explicit_files_without_changing_runtime_loading(string setting)
    {
        var missing = Path.Combine(Path.GetTempPath(), "apim-local-tests", Guid.NewGuid().ToString("n"), "missing.yaml");
        await using var gateway = new GatewayHost(settings: new Dictionary<string, string?> { [setting] = missing });
        var store = gateway.Services.GetRequiredService<ConfigStore>();

        Assert.Empty(store.LoadErrors);
        var errors = new StringWriter();
        Assert.Equal(1, ValidateCommand.Run(gateway.Services, new StringWriter(), errors));
        Assert.Contains(missing, errors.ToString());
        Assert.Contains("doesn't exist", errors.ToString());
    }

    [Fact]
    public async Task Strict_validation_errors_on_undefined_references_and_keeps_runtime_warning_locations()
    {
        await using var gateway = new GatewayHost();
        var store = gateway.Services.GetRequiredService<ConfigStore>();
        var policy = Path.Combine(gateway.Artifacts, "apis", "telemetry", "policy.xml");
        var lines = (await File.ReadAllLinesAsync(policy, TestContext.Current.CancellationToken)).ToList();
        var insertion = lines.FindIndex(line => line.Contains("</inbound>", StringComparison.Ordinal));
        Assert.True(insertion >= 0);

        var inserted = new[]
        {
            "    <set-backend-service backend-id=\"missing-backend\" />",
            "    <set-header name=\"x-missing\"><value>{{missing-value}}</value></set-header>",
            "    <set-header name=\"x-vault\"><value>{{vault-value}}</value></set-header>",
            "    <set-body template=\"liquid\">literal</set-body>",
        };
        lines.InsertRange(insertion, inserted);

        var vaultDirectory = Path.Combine(gateway.Artifacts, "named values", "vault-value");
        Directory.CreateDirectory(vaultDirectory);
        await File.WriteAllTextAsync(Path.Combine(vaultDirectory, "namedValueInformation.json"),
            """{"properties":{"displayName":"vault-value","keyVault":{"secretIdentifier":"https://vault/secret"}}}""",
            TestContext.Current.CancellationToken);
        await File.WriteAllLinesAsync(policy, lines, TestContext.Current.CancellationToken);
        await store.ReloadAsync("test");

        Assert.Empty(store.LoadErrors);
        var runtimeWarnings = store.Current.WarningDiagnostics;
        Assert.Contains(runtimeWarnings, d => d.Message.Contains("missing-backend", StringComparison.Ordinal) && d.Line == insertion + 1);
        Assert.Contains(runtimeWarnings, d => d.Message.Contains("missing-value", StringComparison.Ordinal) && d.Line == insertion + 2);
        Assert.Contains(runtimeWarnings, d => d.Message.Contains("vault-value", StringComparison.Ordinal) && d.Line == insertion + 3);

        var warnings = new StringWriter();
        var errors = new StringWriter();
        Assert.Equal(1, ValidateCommand.Run(gateway.Services, warnings, errors));
        Assert.Contains($"policy.xml:{insertion + 4}:", warnings.ToString());
        Assert.Contains("template=", warnings.ToString());
        var output = errors.ToString();
        Assert.Contains("missing-backend", output);
        Assert.Contains("missing-value", output);
        Assert.Contains("vault-value", output);
        Assert.Contains($"policy.xml:{insertion + 1}", output);
        Assert.Contains($"policy.xml:{insertion + 2}", output);
        Assert.Contains($"policy.xml:{insertion + 3}", output);
    }
}
