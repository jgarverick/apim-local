// The contract between the apim-local gateway and the tools that start it, such as the Aspire hosting
// package: setting names, management endpoints, and the image. This file compiles into both the gateway
// and ApimLocal.Aspire.Hosting, so a change to the contract is one change in one pull request.

namespace ApimLocal.Contract;

internal static class GatewayContract
{
    /// <summary>The container image the gateway ships as. Each release tags it with the release's version.</summary>
    public const string Image = "ghcr.io/jgarverick/apim-local";

    /// <summary>The port the container image listens on.</summary>
    public const int ContainerPort = 8080;

    /// <summary>The .NET tool's command.</summary>
    public const string ToolCommand = "apim-local";

    /// <summary>
    /// Plain <c>Urls</c>, not <c>ASPNETCORE_URLS</c>: the gateway's appsettings.json sets <c>Urls</c>, and plain
    /// environment variables load after it.
    /// </summary>
    public const string UrlsVariable = "Urls";

    /// <summary>Gateway settings, as environment variables.</summary>
    public static class Settings
    {
        public const string ConfigPath = "Gateway__ConfigPath";
        public const string LocalSettingsPath = "Gateway__LocalSettingsPath";
        public const string OverridesPath = "Gateway__OverridesPath";
        public const string ManagementKey = "Gateway__ManagementKey";
        public const string GeneratedPath = "Gateway__GeneratedPath";
        public const string PollIntervalSeconds = "Gateway__PollIntervalSeconds";
        public const string ExpressionSourceMapping = "Gateway__ExpressionSourceMapping";
    }

    /// <summary>
    /// Local settings from configuration, layered over apim-local.yaml. Entries are indexed, with a name, so any
    /// APIM name works: <c>ApimLocal__Backends__0__Name</c>, <c>ApimLocal__Backends__0__Url</c>.
    /// </summary>
    public static class LocalSettings
    {
        public const string Section = "ApimLocal";

        public const string Backends = "Backends";
        public const string Apis = "Apis";
        public const string NamedValues = "NamedValues";
        public const string Subscriptions = "Subscriptions";

        public const string Name = "Name";
        public const string Url = "Url";
        public const string Headers = "Headers";
        public const string ServiceUrl = "ServiceUrl";
        public const string Value = "Value";
        public const string Key = "Key";
        public const string SecondaryKey = "SecondaryKey";
        public const string Scope = "Scope";

        /// <summary>The environment variable for one field of one entry, such as <c>ApimLocal__Backends__0__Url</c>.</summary>
        public static string Variable(string section, int index, string field) => $"{Section}__{section}__{index}__{field}";
    }

    /// <summary>Management endpoints. Every path but <see cref="Health"/> requires the management key when one is set.</summary>
    public static class Endpoints
    {
        public const string Health = "/_local/health";
        public const string Info = "/_local/api/info";
        public const string Reload = "/_local/api/reload";
        public const string RateLimitsReset = "/_local/api/ratelimits/reset";
        public const string UiSession = "/_local/api/ui-session";
        public const string ControlSurface = "/_local/ui";
        public const string Config = "/_local/api/config";
        public const string EffectivePolicy = "/_local/api/policy";
        public const string Toggles = "/_local/api/toggles";
        public const string TogglePolicy = "/_local/api/toggles/{policy}";
        public const string Token = "/_local/token";
    }

    /// <summary>The header that carries the management key.</summary>
    public const string ManagementKeyHeader = "X-ApimLocal-Key";

    /// <summary>The <c>status</c> values <see cref="Endpoints.Health"/> returns.</summary>
    public static class HealthStatus
    {
        public const string Unavailable = "unavailable";
        public const string Degraded = "degraded";
        public const string Ok = "ok";
    }
}
