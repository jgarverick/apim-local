using ApimLocal.Configuration;
using ApimLocal.Policies;
using Xunit;

namespace ApimLocal.Tests;

/// <summary>The cache-store-value, cache-lookup-value and cache-remove-value backing store, without a gateway or credentials.</summary>
public sealed class ValueCacheTests
{
    private static GatewaySnapshot NewSnapshot() => new()
    {
        Apis = Array.Empty<ApiDefinition>(),
        Policies = new Dictionary<(string, string, string), PolicyDocument>(),
        Backends = new Dictionary<string, BackendDefinition>(),
        Products = new Dictionary<string, ProductDefinition>(),
        Groups = new Dictionary<string, GroupDefinition>(),
        Users = new Dictionary<string, UserDefinition>(),
        OAuthClients = new Dictionary<string, OAuthClientDefinition>(),
        Subscriptions = Array.Empty<SubscriptionDefinition>(),
        NamedValues = new Dictionary<string, string>(),
        Warnings = Array.Empty<string>(),
        Sources = Array.Empty<string>(),
        EffectivePolicies = new Dictionary<(string, string, string), string>(),
        PolicyNames = Array.Empty<string>(),
        DisabledPolicies = Array.Empty<string>(),
    };

    [Fact]
    public void Stored_value_is_returned_for_the_same_snapshot_and_key()
    {
        using var cache = new ValueCache();
        var snapshot = NewSnapshot();

        cache.Set(new ValueCache.Key(snapshot, "token"), "abc", TimeSpan.FromMinutes(1));

        Assert.True(cache.TryGet(new ValueCache.Key(snapshot, "token"), out var value));
        Assert.Equal("abc", value);
    }

    [Fact]
    public void Missing_key_is_not_found()
    {
        using var cache = new ValueCache();

        Assert.False(cache.TryGet(new ValueCache.Key(NewSnapshot(), "absent"), out var value));
        Assert.Null(value);
    }

    [Fact]
    public void Entries_are_scoped_to_the_snapshot_that_stored_them()
    {
        using var cache = new ValueCache();
        var stored = NewSnapshot();
        var reloaded = NewSnapshot();

        cache.Set(new ValueCache.Key(stored, "token"), "abc", TimeSpan.FromMinutes(1));

        Assert.False(cache.TryGet(new ValueCache.Key(reloaded, "token"), out _));
    }

    [Fact]
    public void Removed_entry_is_no_longer_found()
    {
        using var cache = new ValueCache();
        var snapshot = NewSnapshot();
        var key = new ValueCache.Key(snapshot, "token");
        cache.Set(key, "abc", TimeSpan.FromMinutes(1));

        cache.Remove(key);

        Assert.False(cache.TryGet(key, out _));
    }

    [Fact]
    public void Removing_a_missing_key_does_nothing()
    {
        using var cache = new ValueCache();

        cache.Remove(new ValueCache.Key(NewSnapshot(), "absent"));

        Assert.False(cache.TryGet(new ValueCache.Key(NewSnapshot(), "absent"), out _));
    }

    [Fact]
    public async Task Entry_expires_after_its_duration()
    {
        using var cache = new ValueCache();
        var key = new ValueCache.Key(NewSnapshot(), "short-lived");

        cache.Set(key, "abc", TimeSpan.FromMilliseconds(300));
        Assert.True(cache.TryGet(key, out _));

        await Task.Delay(TimeSpan.FromMilliseconds(1500), TestContext.Current.CancellationToken);

        Assert.False(cache.TryGet(key, out _));
    }
}
