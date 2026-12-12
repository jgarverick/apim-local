using ApimLocal.Configuration;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using Xunit;

namespace ApimLocal.Tests;

public sealed class ConfigurationSettingsTests
{
    private static IConfiguration Configuration(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void Read_returns_null_without_an_ApimLocal_section()
        => Assert.Null(ConfigurationSettings.Read(Configuration(("Gateway:ConfigPath", "config"))));

    [Fact]
    public void Read_takes_indexed_entries_with_names()
    {
        var settings = ConfigurationSettings.Read(Configuration(
            ("ApimLocal:Backends:0:Name", "shop-backend"),
            ("ApimLocal:Backends:0:Url", "http://localhost:5100"),
            ("ApimLocal:Backends:1:Name", "with-headers"),
            ("ApimLocal:Backends:1:Url", "http://localhost:5200"),
            ("ApimLocal:Backends:1:Headers:x-env", "local"),
            ("ApimLocal:Apis:0:Name", "shop"),
            ("ApimLocal:Apis:0:ServiceUrl", "http://localhost:5100/shop"),
            ("ApimLocal:NamedValues:0:Name", "jwt.signing-key"),
            ("ApimLocal:NamedValues:0:Value", "secret"),
            ("ApimLocal:Subscriptions:0:Name", "local-dev"),
            ("ApimLocal:Subscriptions:0:Key", "k1"),
            ("ApimLocal:Subscriptions:0:SecondaryKey", "k2"),
            ("ApimLocal:Subscriptions:0:Scope", "all")))!;

        Assert.Equal("http://localhost:5100", settings["backends"]!["shop-backend"]!.ToString());
        Assert.Equal("http://localhost:5200", settings["backends"]!["with-headers"]!["url"]!.ToString());
        Assert.Equal("local", settings["backends"]!["with-headers"]!["headers"]!["x-env"]!.ToString());
        Assert.Equal("http://localhost:5100/shop", settings["apis"]!["shop"]!["serviceUrl"]!.ToString());
        Assert.Equal("secret", settings["namedValues"]!["jwt.signing-key"]!.ToString());
        var subscription = Assert.Single(settings["subscriptions"]!);
        Assert.Equal("local-dev", subscription["name"]!.ToString());
        Assert.Equal("k2", subscription["secondaryKey"]!.ToString());
        Assert.Equal("all", subscription["scope"]!.ToString());
    }

    [Fact]
    public void Read_takes_names_as_keys()
    {
        var settings = ConfigurationSettings.Read(Configuration(
            ("ApimLocal:NamedValues:jwt-issuer", "https://issuer"),
            ("ApimLocal:Backends:shop-backend", "http://localhost:5100")))!;

        Assert.Equal("https://issuer", settings["namedValues"]!["jwt-issuer"]!.ToString());
        Assert.Equal("http://localhost:5100", settings["backends"]!["shop-backend"]!.ToString());
    }

    [Fact]
    public void Layer_replaces_matching_entries_and_keeps_the_rest()
    {
        var file = JObject.Parse("""
        {
          "backends": { "shop-backend": "http://file", "other": "http://other" },
          "apis": { "shop": { "serviceUrl": "http://file/shop", "headers": { "a": "b" } } },
          "namedValues": { "kept": "1", "replaced": "file" },
          "subscriptions": [ { "name": "local-dev", "key": "file-key", "scope": "all" }, { "name": "starter", "key": "s" } ],
          "disabledPolicies": [ "ip-filter" ]
        }
        """);
        var configuration = JObject.Parse("""
        {
          "backends": { "shop-backend": "http://config" },
          "apis": { "shop": { "serviceUrl": "http://config/shop" } },
          "namedValues": { "replaced": "config", "added": "2" },
          "subscriptions": [ { "name": "local-dev", "key": "config-key" }, { "name": "new", "key": "n", "scope": "all" } ]
        }
        """);

        var result = ConfigurationSettings.Layer(file, configuration)!;

        Assert.Equal("http://config", result["backends"]!["shop-backend"]!.ToString());
        Assert.Equal("http://other", result["backends"]!["other"]!.ToString());
        Assert.Equal("http://config/shop", result["apis"]!["shop"]!["serviceUrl"]!.ToString());
        Assert.Equal("b", result["apis"]!["shop"]!["headers"]!["a"]!.ToString());
        Assert.Equal("1", result["namedValues"]!["kept"]!.ToString());
        Assert.Equal("config", result["namedValues"]!["replaced"]!.ToString());
        Assert.Equal("2", result["namedValues"]!["added"]!.ToString());

        var subscriptions = result["subscriptions"]!.Children<JObject>().ToDictionary(s => s["name"]!.ToString());
        Assert.Equal("config-key", subscriptions["local-dev"]["key"]!.ToString());
        Assert.Equal("all", subscriptions["local-dev"]["scope"]!.ToString());
        Assert.Equal("s", subscriptions["starter"]["key"]!.ToString());
        Assert.Equal("n", subscriptions["new"]["key"]!.ToString());
        Assert.Equal("ip-filter", result["disabledPolicies"]![0]!.ToString());

        // The file's object isn't changed.
        Assert.Equal("http://file", file["backends"]!["shop-backend"]!.ToString());
    }

    [Fact]
    public void Layer_without_a_file_uses_the_configuration_alone()
    {
        var configuration = JObject.Parse("""{ "namedValues": { "a": "1" } }""");
        Assert.Equal("1", ConfigurationSettings.Layer(null, configuration)!["namedValues"]!["a"]!.ToString());
        Assert.Null(ConfigurationSettings.Layer(null, null));
    }
}
