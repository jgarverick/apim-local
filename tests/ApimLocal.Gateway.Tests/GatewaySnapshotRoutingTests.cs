using ApimLocal.Configuration;
using Xunit;

namespace ApimLocal.Tests;

public sealed class GatewaySnapshotRoutingTests
{
    [Fact]
    public void The_longest_route_prefix_wins_over_a_shorter_one()
    {
        var snapshot = Snapshot(
            Api("root", "", operations: Op("root-get", "GET", "/*")),
            Api("orders", "/orders", operations: Op("orders-get", "GET", "/{id}")));

        var (api, match) = snapshot.Match("GET", "/orders/42", NoHeaders, NoQuery);

        Assert.Equal("orders", api!.Id);
        Assert.Equal("orders-get", match!.Operation.Id);
        Assert.Equal("42", match.Parameters["id"]);
    }

    [Fact]
    public void A_prefix_only_matches_on_a_segment_boundary()
    {
        var snapshot = Snapshot(Api("orders", "/orders", operations: Op("list", "GET", "/")));

        var (api, match) = snapshot.Match("GET", "/ordersx", NoHeaders, NoQuery);

        Assert.Null(api);
        Assert.Null(match);
    }

    [Fact]
    public void The_most_specific_operation_wins_within_an_api()
    {
        var snapshot = Snapshot(Api("orders", "/orders", operations: new[]
        {
            Op("by-id", "GET", "/{id}"),
            Op("recent", "GET", "/recent"),
        }));

        var (_, match) = snapshot.Match("GET", "/orders/recent", NoHeaders, NoQuery);

        Assert.Equal("recent", match!.Operation.Id);
    }

    [Fact]
    public void A_method_mismatch_yields_no_match_but_the_api_is_still_reported()
    {
        var snapshot = Snapshot(Api("orders", "/orders", operations: Op("list", "GET", "/")));

        var (api, match) = snapshot.Match("DELETE", "/orders", NoHeaders, NoQuery);

        Assert.Equal("orders", api!.Id);
        Assert.Null(match);
    }

    [Fact]
    public void Options_falls_back_to_any_operation_on_the_same_path_for_cors_preflight()
    {
        var snapshot = Snapshot(Api("orders", "/orders", operations: Op("update", "PUT", "/{id}")));

        var (_, match) = snapshot.Match("OPTIONS", "/orders/5", NoHeaders, NoQuery);

        Assert.Equal("update", match!.Operation.Id);
    }

    [Fact]
    public void A_wildcard_method_operation_matches_any_method()
    {
        var snapshot = Snapshot(Api("passthrough", "/p", operations: Op("any", "*", "/*")));

        var (_, match) = snapshot.Match("PATCH", "/p/a/b", NoHeaders, NoQuery);

        Assert.Equal("any", match!.Operation.Id);
    }

    [Fact]
    public void A_header_versioned_api_is_chosen_by_the_version_header()
    {
        var snapshot = Snapshot(
            Api("v1", "/svc", VersioningScheme.Header, version: "v1", operations: Op("v1-get", "GET", "/")),
            Api("v2", "/svc", VersioningScheme.Header, version: "v2", operations: Op("v2-get", "GET", "/")));

        var (api, _) = snapshot.Match("GET", "/svc", Headers(("Api-Version", "v2")), NoQuery);

        Assert.Equal("v2", api!.Id);
    }

    [Fact]
    public void A_query_versioned_api_is_chosen_by_the_version_query_parameter()
    {
        var snapshot = Snapshot(
            Api("v1", "/svc", VersioningScheme.Query, version: "v1", operations: Op("v1-get", "GET", "/")),
            Api("v2", "/svc", VersioningScheme.Query, version: "v2", operations: Op("v2-get", "GET", "/")));

        var (api, _) = snapshot.Match("GET", "/svc", NoHeaders, Query(("api-version", "V1")));

        Assert.Equal("v1", api!.Id);
    }

    [Fact]
    public void A_versioned_request_with_no_matching_version_falls_back_to_the_unversioned_api()
    {
        var snapshot = Snapshot(
            Api("v1", "/svc", VersioningScheme.Header, version: "v1", operations: Op("v1-get", "GET", "/")),
            Api("plain", "/svc", VersioningScheme.None, operations: Op("plain-get", "GET", "/")));

        var (api, match) = snapshot.Match("GET", "/svc", Headers(("Api-Version", "v9")), NoQuery);

        Assert.Equal("plain", api!.Id);
        Assert.Equal("plain-get", match!.Operation.Id);
    }

    [Fact]
    public void A_versioned_request_with_no_matching_version_and_no_fallback_matches_no_operation()
    {
        var snapshot = Snapshot(Api("v1", "/svc", VersioningScheme.Header, version: "v1", operations: Op("v1-get", "GET", "/")));

        var (api, match) = snapshot.Match("GET", "/svc", Headers(("Api-Version", "v9")), NoQuery);

        Assert.Equal("v1", api!.Id);
        Assert.Null(match);
    }

    [Fact]
    public void A_custom_version_header_name_is_honoured()
    {
        var api = Api("v2", "/svc", VersioningScheme.Header, version: "v2", operations: Op("v2-get", "GET", "/"));
        api.VersionHeaderName = "X-Release";
        var snapshot = Snapshot(api);

        var (matched, _) = snapshot.Match("GET", "/svc", Headers(("X-Release", "v2")), NoQuery);

        Assert.Equal("v2", matched!.Id);
    }

    private static GatewaySnapshot Snapshot(params ApiDefinition[] apis) => new()
    {
        Apis = apis,
        Policies = new Dictionary<(string, string, string), ApimLocal.Policies.PolicyDocument>(),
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

    private static ApiDefinition Api(string id, string routePrefix, VersioningScheme scheme = VersioningScheme.None, string? version = null, params OperationDefinition[] operations)
    {
        var api = new ApiDefinition
        {
            Id = id,
            Name = id,
            RoutePrefix = routePrefix,
            VersioningScheme = scheme,
            Version = version,
            Operations = operations.ToList(),
        };
        api.MatchOrder = operations.OrderByDescending(o => o.Matcher!.Specificity).ToArray();
        return api;
    }

    private static OperationDefinition Op(string id, string method, string urlTemplate) => new()
    {
        Id = id,
        Method = method,
        UrlTemplate = urlTemplate,
        Matcher = new UrlTemplateMatcher(urlTemplate),
    };

    private static Func<string, string?> NoHeaders => _ => null;
    private static Func<string, string?> NoQuery => _ => null;

    private static Func<string, string?> Headers(params (string Name, string Value)[] values) =>
        name => values.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static Func<string, string?> Query(params (string Name, string Value)[] values) => Headers(values);
}
