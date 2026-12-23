using System.Text.Json;
using Aspire.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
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
    public async Task Waits_for_another_AppHost_to_finish_changing_the_file()
    {
        DiscoveryFile.Upsert(File, Entry("mine"));
        Task upsert;
        // What another AppHost holds while it reads and writes the file.
        await using (new FileStream(DiscoveryFile.LockFor(File), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            upsert = Task.Run(() => DiscoveryFile.Upsert(File, Entry("other")), TestContext.Current.CancellationToken);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(upsert.IsCompleted);
            Assert.Equal("mine", Assert.Single(DiscoveryFile.Read(File)).Name);
        }
        await upsert;
        Assert.Equal(["mine", "other"], DiscoveryFile.Read(File).Select(e => e.Name));
    }

    [Fact]
    public async Task Remove_waits_for_a_publish_when_the_file_is_not_yet_visible()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        Task remove;
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (new FileStream(DiscoveryFile.LockFor(File), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            remove = Task.Run(() =>
            {
                started.SetResult(true);
                DiscoveryFile.Remove(File, "publishing", Environment.ProcessId);
            }, TestContext.Current.CancellationToken);
            await started.Task.WaitAsync(TestContext.Current.CancellationToken);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(remove.IsCompleted);

            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(
                new { Version = DiscoveryFile.Version, Gateways = new[] { Entry("publishing") } },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }

        await remove;
        Assert.False(System.IO.File.Exists(File));
    }

    [Fact]
    public async Task A_gateway_that_times_out_is_asked_again()
    {
        var calls = 0;
        var info = await ApimLocalDiscovery.InfoAsync(_ => ++calls < 3
            ? throw new TaskCanceledException("The request timed out.")
            : Task.FromResult<(bool, int, JsonElement?)>((true, 200, JsonSerializer.SerializeToElement(new { processId = 7 }))),
            NullLogger.Instance, TestContext.Current.CancellationToken);
        Assert.Equal(3, calls);
        Assert.Equal(7, info.GetProperty("processId").GetInt32());
    }

    [Fact]
    public async Task Stops_asking_when_the_gateway_stops()
        => await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ApimLocalDiscovery.InfoAsync(
            token => Task.FromCanceled<(bool, int, JsonElement?)>(token), NullLogger.Instance, new CancellationToken(canceled: true)));

    [Fact]
    public void A_stopped_gateway_isnt_written()
    {
        Assert.Throws<OperationCanceledException>(() => DiscoveryFile.Upsert(File, Entry("apim"), new CancellationToken(canceled: true)));
        Assert.False(System.IO.File.Exists(File));
    }

    [Fact]
    public void Only_you_can_read_the_key_and_existing_gitignore_covers_discovery_files()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        var ignore = Path.Combine(Path.GetDirectoryName(File)!, ".gitignore");
        System.IO.File.WriteAllText(ignore, "# keep existing rules\ncustom.txt\n");

        DiscoveryFile.Upsert(File, Entry("apim"));
        DiscoveryFile.Upsert(File, Entry("apim"));
        var rules = System.IO.File.ReadAllLines(ignore);
        Assert.Contains("# keep existing rules", rules);
        Assert.Contains("custom.txt", rules);
        Assert.Equal(1, rules.Count(rule => rule == "aspire.*"));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, System.IO.File.GetUnixFileMode(File));
    }

    [Theory]
    [InlineData("generated/", "generated/\naspire.*\n")]
    [InlineData("generated/\n", "generated/\naspire.*\n")]
    [InlineData("*\n", "*\n")]
    [InlineData("*\n!aspire.json\n", "*\n!aspire.json\naspire.*\n")]
    [InlineData("aspire.*\n!aspire.json.*.tmp\n", "aspire.*\n!aspire.json.*.tmp\naspire.*\n")]
    public void Adds_to_a_gitignore_that_doesnt_cover_the_key(string rules, string expected)
    {
        var ignore = Path.Combine(_root, ".apim-local", ".gitignore");
        Directory.CreateDirectory(Path.GetDirectoryName(ignore)!);
        System.IO.File.WriteAllText(ignore, rules);
        DiscoveryFile.Upsert(File, Entry("dev"));
        DiscoveryFile.Upsert(File, Entry("test"));
        Assert.Equal(expected, System.IO.File.ReadAllText(ignore));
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
