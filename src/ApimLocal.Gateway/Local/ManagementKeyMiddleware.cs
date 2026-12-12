using System.Security.Cryptography;
using System.Text;
using ApimLocal.Configuration;
using Microsoft.Extensions.Options;

namespace ApimLocal.Local;

/// <summary>
/// Requires the management key (Gateway:ManagementKey) on management endpoints when one is set.
/// Accepts it as the <c>X-ApimLocal-Key</c> header, or as the control surface's cookie, which
/// <c>/_local/ui?key=…</c> sets so the page and its event stream work without the key in page script.
/// An embedded control surface uses a <see cref="UiSessions"/> session instead: in the
/// <c>X-ApimLocal-Session</c> header, or in the <c>session</c> query parameter for the page itself and its
/// event stream, which can't send headers.
/// </summary>
public sealed class ManagementKeyMiddleware
{
    public const string HeaderName = ApimLocal.Contract.GatewayContract.ManagementKeyHeader;
    public const string CookieName = "apim-local-key";

    /// <summary>Endpoints that policies, backends, or discovery call, so they never require the key.</summary>
    private static readonly string[] OpenPrefixes = { "/_local/health", "/_local/echo", "/_local/oauth/" };

    private readonly RequestDelegate _next;
    private readonly byte[]? _key;

    public ManagementKeyMiddleware(RequestDelegate next, IOptions<GatewayOptions> options)
    {
        _next = next;
        var key = options.Value.ManagementKey;
        _key = string.IsNullOrEmpty(key) ? null : Encoding.UTF8.GetBytes(key);
    }

    public async Task InvokeAsync(HttpContext http, UiSessions sessions)
    {
        var path = http.Request.Path.Value ?? string.Empty;
        if (_key is null || !IsProtected(path))
        {
            await _next(http);
            return;
        }

        if (Matches(http.Request.Headers[HeaderName].ToString()) || Matches(http.Request.Cookies[CookieName])
            || sessions.IsValid(http.Request.Headers[UiSessions.HeaderName].ToString())
            || (path.TrimEnd('/') is "/_local/ui" or "/_local/api/events" && sessions.IsValid(http.Request.Query[UiSessions.QueryName].ToString())))
        {
            await _next(http);
            return;
        }

        // Opening the control surface with ?key= sets the cookie and drops the key from the address.
        if (path.TrimEnd('/') is "/_local/ui" or "/_local" && Matches(http.Request.Query["key"].ToString()))
        {
            http.Response.Cookies.Append(CookieName, Encoding.UTF8.GetString(_key), new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Path = "/_local",
                Secure = http.Request.IsHttps,
            });
            http.Response.Redirect("/_local/ui");
            return;
        }

        http.Response.StatusCode = StatusCodes.Status401Unauthorized;
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync($"{{\"statusCode\":401,\"message\":\"This gateway requires a management key. Send it in the {HeaderName} header.\"}}");
    }

    private static bool IsProtected(string path)
        => (path.Equals("/_local", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/_local/", StringComparison.OrdinalIgnoreCase))
           && !OpenPrefixes.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    private bool Matches(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate)) return false;
        var bytes = Encoding.UTF8.GetBytes(candidate);
        return bytes.Length == _key!.Length && CryptographicOperations.FixedTimeEquals(bytes, _key);
    }
}
