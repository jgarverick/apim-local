using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace ApimLocal.Local;

/// <summary>
/// Sessions for the control surface when it's embedded, for example in an editor webview. Browsers don't set
/// the key's SameSite=Strict cookie in an embedded frame, so a tool that holds the management key mints a
/// session with <c>POST /_local/api/ui-session</c> and loads <c>/_local/ui?session=…</c>. The page sends the
/// session on its own requests, so the management key never reaches page script. Sessions last until the
/// gateway stops.
/// </summary>
public sealed class UiSessions
{
    public const string HeaderName = "X-ApimLocal-Session";
    public const string QueryName = "session";
    private const int MaxSessions = 100;

    private readonly ConcurrentDictionary<string, DateTimeOffset> _sessions = new(StringComparer.Ordinal);

    public string Create()
    {
        var session = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        _sessions[session] = DateTimeOffset.UtcNow;

        // Keep the newest sessions if a tool keeps opening panels.
        if (_sessions.Count > MaxSessions)
            foreach (var old in _sessions.OrderBy(s => s.Value).Take(_sessions.Count - MaxSessions))
                _sessions.TryRemove(old.Key, out _);
        return session;
    }

    public bool IsValid(string? session) => !string.IsNullOrEmpty(session) && _sessions.ContainsKey(session);
}
