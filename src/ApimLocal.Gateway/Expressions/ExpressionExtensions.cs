using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;

namespace ApimLocal.Expressions;

/// <summary>Mirrors the APIM <c>Jwt</c> type returned by <c>AsJwt()</c> and validate-jwt.</summary>
public sealed class Jwt
{
    internal Jwt(JsonWebToken token)
    {
        Algorithm = token.Alg;
        Type = token.Typ;
        Id = token.Id;
        Issuer = token.Issuer;
        Subject = token.Subject;
        Audiences = token.Audiences.ToArray();
        ExpirationTime = token.ValidTo == DateTime.MinValue ? null : token.ValidTo;
        NotBefore = token.ValidFrom == DateTime.MinValue ? null : token.ValidFrom;
        IssuedAt = token.IssuedAt == DateTime.MinValue ? null : token.IssuedAt;
        Claims = token.Claims
            .GroupBy(c => c.Type, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(c => c.Value).ToArray(), StringComparer.Ordinal);
    }

    public string Algorithm { get; }
    public string Type { get; }
    public string Id { get; }
    public string Issuer { get; }
    public string Subject { get; }
    public IEnumerable<string> Audiences { get; }
    public DateTime? ExpirationTime { get; }
    public DateTime? NotBefore { get; }
    public DateTime? IssuedAt { get; }
    public IReadOnlyDictionary<string, string[]> Claims { get; }
}

/// <summary>Helper methods available inside policy expressions, matching APIM's built-ins.</summary>
public static class ExpressionExtensions
{
    public static Jwt? AsJwt(this string? value)
    {
        return TryParseJwt(value, out var jwt) ? jwt : null;
    }

    public static bool TryParseJwt(this string? value, out Jwt? jwt)
    {
        jwt = null;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var raw = value.Trim();
        if (raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) raw = raw[7..].Trim();
        try
        {
            jwt = new Jwt(new JsonWebToken(raw));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string? GetValueOrDefault(this IReadOnlyDictionary<string, string[]> claims, string name, string? defaultValue)
        => claims.TryGetValue(name, out var values) && values.Length > 0 ? string.Join(",", values) : defaultValue;

    public static string Base64Encode(this string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    public static string Base64Decode(this string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
}
