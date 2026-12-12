using System.Diagnostics;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Xunit;

namespace ApimLocal.Aspire.Tests;

public sealed class ApimLocalValidationTests
{
    [Fact]
    public async Task Resolve_environment_runs_callbacks_resolves_parameter_expressions_and_keeps_overrides()
    {
        var builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
        var backend = builder.AddContainer("backend", "nginx").WithHttpEndpoint(name: "http");
        var value = builder.AddParameter("value", "resolved-value");
        var nestedEndpointExpression = ReferenceExpression.Create(
            $"inner-{value}-{backend.Resource.GetEndpoint("http").Property(EndpointProperty.TargetPort)}");
        var gateway = builder.AddApimLocalTool("apim")
            .WithArtifacts("artifacts")
            .WithBackend("backend", backend)
            .WithNamedValue("configured", value)
            .WithEnvironment("ApimLocal__NamedValues__0__Name", "overridden")
            .WithEnvironment("parameter-expression", ReferenceExpression.Create($"before-{value}-after"))
            .WithEnvironment("endpoint-expression", ReferenceExpression.Create($"before-{nestedEndpointExpression}-after"));

        var environment = await ApimLocalValidation.ResolveEnvironmentAsync(gateway.Resource, CancellationToken.None);

        Assert.Equal("overridden", environment["ApimLocal__NamedValues__0__Name"]);
        Assert.Equal("resolved-value", environment["ApimLocal__NamedValues__0__Value"]);
        Assert.Equal("before-resolved-value-after", environment["parameter-expression"]);
        Assert.Equal("before-inner-resolved-value-http://localhost-after", environment["endpoint-expression"]);
        Assert.Equal("http://localhost", environment["ApimLocal__Backends__0__Url"]);
    }

    [Fact]
    public async Task Resolve_environment_does_not_replace_unrelated_unresolvable_values_with_endpoint_placeholder()
    {
        var builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
        var backend = builder.AddContainer("backend", "nginx").WithHttpEndpoint(name: "http");
        var gateway = builder.AddApimLocalTool("apim").WithArtifacts("artifacts");
        gateway.Resource.Annotations.Add(new EnvironmentCallbackAnnotation(context =>
        {
            context.EnvironmentVariables["not-a-provider"] = new object();
            context.EnvironmentVariables["endpoint-with-failure"] = ReferenceExpression.Create(
                $"prefix-{new FailingValueProvider()}-{backend.Resource.GetEndpoint("http").Property(EndpointProperty.TargetPort)}");
            context.EnvironmentVariables["omit-me"] = null!;
        }));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ApimLocalValidation.ResolveEnvironmentAsync(gateway.Resource, CancellationToken.None));

        Assert.Contains("Can't resolve environment value", exception.GetBaseException().Message);
        Assert.DoesNotContain("http://localhost", exception.Message);
    }

    [Fact]
    public async Task Endpoint_expression_does_not_hide_unrelated_provider_failure()
    {
        var builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
        var backend = builder.AddContainer("backend", "nginx").WithHttpEndpoint(name: "http");
        var gateway = builder.AddApimLocalTool("apim").WithArtifacts("artifacts");
        gateway.Resource.Annotations.Add(new EnvironmentCallbackAnnotation(context =>
            context.EnvironmentVariables["endpoint-with-failure"] = ReferenceExpression.Create(
                $"prefix-{new FailingValueProvider()}-{backend.Resource.GetEndpoint("http").Property(EndpointProperty.TargetPort)}")));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ApimLocalValidation.ResolveEnvironmentAsync(gateway.Resource, CancellationToken.None));

        Assert.Equal("provider failed", exception.GetBaseException().Message);
    }

    [Fact]
    public async Task Resolve_environment_omits_null_callback_values()
    {
        const string variable = "APIMLOCAL_VALIDATION_NULL_TEST";
        var original = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, "inherited-value");
        try
        {
            var builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
            var gateway = builder.AddApimLocalTool("apim").WithArtifacts("artifacts");
            gateway.Resource.Annotations.Add(new EnvironmentCallbackAnnotation(context =>
                context.EnvironmentVariables[variable] = null!));

            var resolved = await ApimLocalValidation.ResolveEnvironmentDetailsAsync(gateway.Resource, CancellationToken.None);
            var start = ApimLocalValidation.StartInfo(
                gateway.Resource,
                resolved.Values,
                omittedEnvironmentVariables: resolved.OmittedVariables);

            Assert.DoesNotContain(variable, resolved.Values.Keys);
            Assert.DoesNotContain(variable, start.Environment.Keys);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    [Fact]
    public void Validation_container_is_named_and_has_an_explicit_removal_command()
    {
        var builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
        var gateway = builder.AddApimLocal("apim").WithArtifacts("artifacts");
        var name = "apim-local-validation-test";

        var run = ApimLocalValidation.StartInfo(gateway.Resource, new Dictionary<string, string>(), name);
        var remove = ApimLocalValidation.ContainerRemovalStartInfo("docker", name);

        Assert.Contains("--rm", run.ArgumentList);
        Assert.Equal(name, run.ArgumentList[run.ArgumentList.IndexOf("--name") + 1]);
        Assert.Equal(new[] { "rm", "--force", name }, remove.ArgumentList);
    }

    [Fact]
    public async Task Cancelling_validation_wait_kills_the_executable_process_tree()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
            },
        };
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add("sleep 30 & echo $!; wait");
        Assert.True(process.Start());

        var testCancellationToken = TestContext.Current.CancellationToken;
        var childIdLine = await process.StandardOutput.ReadLineAsync(testCancellationToken);
        Assert.True(int.TryParse(childIdLine, out var childId));

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(testCancellationToken);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ApimLocalValidation.WaitForExitAsync(process, cancellation.Token));

        Assert.True(process.HasExited);
        await WaitUntilAsync(() =>
        {
            try
            {
                using var child = Process.GetProcessById(childId);
                return child.HasExited;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }, testCancellationToken);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        var timeout = Stopwatch.StartNew();
        while (!condition())
        {
            if (timeout.Elapsed > TimeSpan.FromSeconds(5))
                throw new TimeoutException("The child process survived validation cancellation.");
            await Task.Delay(25, cancellationToken);
        }
    }

    private sealed class FailingValueProvider : IValueProvider, IManifestExpressionProvider
    {
        public string ValueExpression => "failing";

        public ValueTask<string?> GetValueAsync(CancellationToken cancellationToken)
            => ValueTask.FromException<string?>(new InvalidOperationException("provider failed"));

        public ValueTask<string?> GetValueAsync(ValueProviderContext context, CancellationToken cancellationToken)
            => GetValueAsync(cancellationToken);
    }
}
