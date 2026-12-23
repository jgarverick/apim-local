using Aspire.Hosting;
using Xunit;

namespace ApimLocal.Aspire.Tests;

public sealed class DiscoveryFileTests : IDisposable
{
    private const int NoSuchProcess = int.MaxValue;
    private readonly string _root = Directory.CreateTempSubdirectory("apim-local-discovery-").FullName;
    private string File => DiscoveryFile.PathFor(Path.Combine(_root, "artifacts"))!;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static DiscoveryEntry Entry(string name, int? appHost = null, string url = "http://localhost:5000")
        => new() { Name = name, Url = url, ManagementKey = "key", Mode = "tool", ProcessId = 1, AppHostProcessId = appHost ?? Environment.ProcessId };

    [Fact]
    public void Goes_next_to_the_artifacts_folder()
    {
        Assert.Equal(Path.Combine(_root, ".apim-local", "aspire.json"), File);
        Assert.Equal(File, DiscoveryFile.PathFor(Path.Combine(_root, "artifacts") + Path.DirectorySeparatorChar));
        Assert.Null(DiscoveryFile.PathFor(null));
    }

    [Fact]
    public void Gateways_that_share_an_artifacts_parent_share_the_file()
    {
        DiscoveryFile.Upsert(File, Entry("dev"));
        DiscoveryFile.Upsert(File, Entry("test"));
        DiscoveryFile.Upsert(File, Entry("dev", url: "http://localhost:6000"));
        Assert.Equal(["http://localhost:5000", "http://localhost:6000"], DiscoveryFile.Read(File).Select(e => e.Url));

        DiscoveryFile.Remove(File, "test", Environment.ProcessId);
        Assert.Equal("dev", Assert.Single(DiscoveryFile.Read(File)).Name);
        DiscoveryFile.Remove(File, "dev", Environment.ProcessId);
        Assert.False(System.IO.File.Exists(File));
    }

    [Fact]
    public void Drops_entries_an_AppHost_left_when_it_crashed()
    {
        DiscoveryFile.Upsert(File, Entry("old", NoSuchProcess));
        DiscoveryFile.Upsert(File, Entry("new"));
        Assert.Equal("new", Assert.Single(DiscoveryFile.Read(File)).Name);
    }

    [Fact]
    public void A_stopped_gateway_isnt_written()
    {
        Assert.Throws<OperationCanceledException>(() => DiscoveryFile.Upsert(File, Entry("apim"), new CancellationToken(canceled: true)));
        Assert.False(System.IO.File.Exists(File));
    }

    [Fact]
    public void Only_you_can_read_the_key_and_git_ignores_it()
    {
        DiscoveryFile.Upsert(File, Entry("apim"));
        Assert.Equal("*\n", System.IO.File.ReadAllText(Path.Combine(_root, ".apim-local", ".gitignore")));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, System.IO.File.GetUnixFileMode(File));
    }

    [Fact]
    public void A_damaged_file_reads_as_empty_and_is_replaced()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, "{");
        Assert.Empty(DiscoveryFile.Read(File));
        DiscoveryFile.Upsert(File, Entry("apim"));
        Assert.Single(DiscoveryFile.Read(File));
    }
}
