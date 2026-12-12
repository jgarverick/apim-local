using System.Reflection;
using Aspire.Hosting.ApplicationModel;
using Xunit;

namespace ApimLocal.Aspire.Tests;

public sealed class ImageTagTests
{
    [Theory]
    [InlineData("1.2.0", "1.2.0", true)]
    [InlineData("1.2.0+abc123", "1.2.0", false)]
    [InlineData("1.2.0-rc.1+abc123", "1.2.0-rc.1", true)]
    [InlineData("1.2.0-rc.1", "latest", false)]
    [InlineData("1.2.1-alpha.0.4+abc123", "latest", false)]
    [InlineData(null, "latest", true)]
    public void Image_tag_uses_prerelease_version_only_for_tagged_builds(
        string? informationalVersion,
        string expected,
        bool isTaggedBuild)
        => Assert.Equal(expected, ApimLocalResource.TagFor(informationalVersion, isTaggedBuild));

    [Fact]
    public void Image_tag_uses_the_tag_status_embedded_in_the_assembly()
    {
        var assembly = typeof(ApimLocalResource).Assembly;
        var metadata = Assert.Single(assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(attribute => attribute.Key == "ApimLocalTaggedBuild"));
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        Assert.True(bool.TryParse(metadata.Value, out var isTaggedBuild));
        Assert.Equal(ApimLocalResource.TagFor(version, isTaggedBuild), ApimLocalResource.ImageTag);
    }
}
