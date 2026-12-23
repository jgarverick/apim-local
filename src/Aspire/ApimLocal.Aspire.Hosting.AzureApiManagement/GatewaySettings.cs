using System.Text.RegularExpressions;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.ApimLocalBridge;

/// <summary>Passes the model's local values to the gateway. What the AppHost already set on the gateway wins.</summary>
internal static partial class GatewaySettings
{
    public static void Apply<T>(IResourceBuilder<T> gateway, GeneratedArtifacts artifacts) where T : IApimLocalResource
    {
        var app = gateway.ApplicationBuilder;
        var settings = gateway.Resource.Settings;

        foreach (var backend in artifacts.Backends)
            if (!settings.Backends.Any(b => Same(b.Name, backend.Name))) settings.Backends.Add(backend);

        foreach (var namedValue in artifacts.NamedValues)
            if (!settings.NamedValues.Any(v => Same(v.Name, namedValue.Name))) settings.NamedValues.Add(namedValue);

        foreach (var name in artifacts.KeyVaultNamedValues)
        {
            if (settings.NamedValues.Any(v => Same(v.Name, name))) continue;
            // Aspire asks for the parameter's value in the dashboard when it isn't configured.
            var parameterName = ParameterName(gateway.Resource.Name, name);
            var parameter = app.Resources.OfType<ParameterResource>().FirstOrDefault(p => Same(p.Name, parameterName))
                ?? app.AddParameter(parameterName, secret: true)
                    .WithDescription($"The local value of the Key Vault named value '{name}' in '{gateway.Resource.Name}'.").Resource;
            settings.NamedValues.Add(new ApimLocalNamedValue(name, parameter));
        }

        foreach (var name in artifacts.Subscriptions)
        {
            if (settings.Subscriptions.Any(s => Same(s.Name, name))) continue;
            // API Management generates the keys in Azure, so generate one here, and keep it between runs.
            var parameterName = ParameterName(gateway.Resource.Name, $"{name}-key");
            var key = app.Resources.OfType<ParameterResource>().FirstOrDefault(p => Same(p.Name, parameterName))
                ?? ParameterResourceBuilderExtensions.CreateDefaultPasswordParameter(app, parameterName, special: false);
            settings.Subscriptions.Add(new ApimLocalSubscription(name, key, Scope: null));
        }
    }

    /// <summary>A valid Aspire resource name: letters, digits, and single hyphens.</summary>
    internal static string ParameterName(string gateway, string name)
        => InvalidCharacters().Replace($"{gateway}-{name}", "-").Trim('-');

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("[^A-Za-z0-9]+")]
    private static partial Regex InvalidCharacters();
}
