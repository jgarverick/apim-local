using Newtonsoft.Json.Linq;

namespace ApimLocal.Configuration;

/// <summary>
/// Reads local settings from .NET configuration (environment variables, command-line arguments, or
/// appsettings) under the <c>ApimLocal</c> section, and layers them over <c>apim-local.yaml</c> entry by
/// entry. This lets Aspire, Docker Compose, and CI set backends, API service URLs, named values, and
/// subscription keys without writing a file.
/// </summary>
/// <remarks>
/// Each section takes indexed entries with a <c>Name</c>, which works for any name, including names
/// that can't appear in an environment variable:
/// <code>
/// ApimLocal__Backends__0__Name=shop-backend
/// ApimLocal__Backends__0__Url=http://localhost:5100
/// ApimLocal__Backends__0__Headers__x-env=local
/// ApimLocal__Apis__0__Name=shop
/// ApimLocal__Apis__0__ServiceUrl=http://localhost:5100
/// ApimLocal__NamedValues__0__Name=jwt-signing-key
/// ApimLocal__NamedValues__0__Value=...
/// ApimLocal__Subscriptions__0__Name=local-dev
/// ApimLocal__Subscriptions__0__Key=...
/// ApimLocal__Subscriptions__0__SecondaryKey=...
/// ApimLocal__Subscriptions__0__Scope=all
/// </code>
/// Backends, APIs, and named values also take the name as the key, as in
/// <c>ApimLocal__NamedValues__jwt-issuer=...</c>.
/// </remarks>
public static class ConfigurationSettings
{
    public const string SectionName = ApimLocal.Contract.GatewayContract.LocalSettings.Section;

    /// <summary>Converts the <c>ApimLocal</c> section to the shape of <c>apim-local.yaml</c>, or null when it's empty.</summary>
    public static JObject? Read(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        if (!section.GetChildren().Any()) return null;

        var settings = new JObject();

        var backends = new JObject();
        foreach (var (name, entry) in Named(section.GetSection("Backends")))
        {
            var url = entry["Url"] ?? entry.Value;
            var headers = entry.GetSection("Headers").GetChildren().ToList();
            if (headers.Count == 0)
            {
                if (url is not null) backends[name] = url;
                continue;
            }
            var backend = new JObject();
            if (url is not null) backend["url"] = url;
            backend["headers"] = new JObject(headers.Select(h => new JProperty(h.Key, h.Value ?? string.Empty)));
            backends[name] = backend;
        }
        if (backends.Count > 0) settings["backends"] = backends;

        var apis = new JObject();
        foreach (var (name, entry) in Named(section.GetSection("Apis")))
        {
            if ((entry["ServiceUrl"] ?? entry.Value) is { } serviceUrl) apis[name] = new JObject { ["serviceUrl"] = serviceUrl };
        }
        if (apis.Count > 0) settings["apis"] = apis;

        var namedValues = new JObject();
        foreach (var (name, entry) in Named(section.GetSection("NamedValues")))
        {
            if ((entry["Value"] ?? entry.Value) is { } value) namedValues[name] = value;
        }
        if (namedValues.Count > 0) settings["namedValues"] = namedValues;

        var subscriptions = new JArray();
        foreach (var entry in section.GetSection("Subscriptions").GetChildren())
        {
            var name = entry["Name"] ?? (int.TryParse(entry.Key, out _) ? null : entry.Key);
            if (name is null) continue;
            var subscription = new JObject { ["name"] = name };
            if (entry["Key"] is { } key) subscription["key"] = key;
            if (entry["SecondaryKey"] is { } secondaryKey) subscription["secondaryKey"] = secondaryKey;
            if (entry["Scope"] is { } scope) subscription["scope"] = scope;
            subscriptions.Add(subscription);
        }
        if (subscriptions.Count > 0) settings["subscriptions"] = subscriptions;

        return settings.Count > 0 ? settings : null;
    }

    /// <summary>
    /// Layers configuration settings over the file's, entry by entry: a backend, API, named value, or
    /// subscription from configuration replaces or extends the file's entry of the same name, and every
    /// other entry in the file stays.
    /// </summary>
    public static JObject? Layer(JObject? file, JObject? configuration)
    {
        if (configuration is null) return file;
        var result = (JObject?)file?.DeepClone() ?? new JObject();

        foreach (var sectionName in new[] { "backends", "namedValues" })
        {
            if (configuration[sectionName] is not JObject entries) continue;
            var target = result[sectionName] as JObject ?? new JObject();
            foreach (var entry in entries.Properties()) target[entry.Name] = entry.Value.DeepClone();
            result[sectionName] = target;
        }

        if (configuration["apis"] is JObject apis)
        {
            var target = result["apis"] as JObject ?? new JObject();
            foreach (var api in apis.Properties())
            {
                var existing = target[api.Name] as JObject ?? new JObject();
                existing.Merge(api.Value, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
                target[api.Name] = existing;
            }
            result["apis"] = target;
        }

        if (configuration["subscriptions"] is JArray subscriptions)
        {
            var target = result["subscriptions"] as JArray ?? new JArray();
            foreach (var subscription in subscriptions.OfType<JObject>())
            {
                var name = subscription.Value<string>("name");
                var existing = target.OfType<JObject>().FirstOrDefault(s => string.Equals(s.Value<string>("name"), name, StringComparison.Ordinal));
                if (existing is null) target.Add(subscription.DeepClone());
                else existing.Merge(subscription);
            }
            result["subscriptions"] = target;
        }

        return result;
    }

    /// <summary>Entries keyed by index with a Name, or keyed by the name itself.</summary>
    private static IEnumerable<(string Name, IConfigurationSection Entry)> Named(IConfigurationSection section)
    {
        foreach (var entry in section.GetChildren())
        {
            var name = entry["Name"];
            if (name is null && !int.TryParse(entry.Key, out _)) name = entry.Key;
            if (string.IsNullOrEmpty(name)) continue;
            yield return (name, entry);
        }
    }
}
