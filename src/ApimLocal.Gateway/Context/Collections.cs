using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace ApimLocal.Context;

/// <summary>
/// Case-insensitive multi-value collection used for headers and query parameters.
/// Mirrors the APIM <c>IReadOnlyDictionary&lt;string, string[]&gt;</c> shape, including the
/// <c>GetValueOrDefault(name, default)</c> helper that joins values with commas.
/// </summary>
public sealed class HeaderCollection : IReadOnlyDictionary<string, string[]>
{
    private readonly Dictionary<string, string[]> _items = new(StringComparer.OrdinalIgnoreCase);

    public HeaderCollection() { }

    public HeaderCollection(IEnumerable<KeyValuePair<string, string[]>> items)
    {
        foreach (var kv in items) _items[kv.Key] = kv.Value;
    }

    /// <summary>Returns the comma-joined values for <paramref name="name"/>, or <paramref name="defaultValue"/>.</summary>
    public string? GetValueOrDefault(string name, string? defaultValue = null)
        => _items.TryGetValue(name, out var v) && v.Length > 0 ? string.Join(",", v) : defaultValue;

    internal void Set(string name, params string[] values) => _items[name] = values;

    internal void Append(string name, params string[] values)
        => _items[name] = _items.TryGetValue(name, out var existing) ? existing.Concat(values).ToArray() : values;

    internal bool Remove(string name) => _items.Remove(name);

    internal HeaderCollection Clone() => new(_items);

    public string[] this[string key] => _items[key];
    public IEnumerable<string> Keys => _items.Keys;
    public IEnumerable<string[]> Values => _items.Values;
    public int Count => _items.Count;
    public bool ContainsKey(string key) => _items.ContainsKey(key);
    public bool TryGetValue(string key, [MaybeNullWhen(false)] out string[] value) => _items.TryGetValue(key, out value);
    public IEnumerator<KeyValuePair<string, string[]>> GetEnumerator() => _items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Mirrors APIM <c>context.Variables</c>.</summary>
public sealed class VariableCollection : IReadOnlyDictionary<string, object>
{
    private readonly Dictionary<string, object> _items = new(StringComparer.Ordinal);

    public T GetValueOrDefault<T>(string name, T defaultValue = default!)
        => _items.TryGetValue(name, out var v) && v is T typed ? typed : defaultValue;

    public object? GetValueOrDefault(string name) => _items.TryGetValue(name, out var v) ? v : null;

    internal void Set(string name, object? value)
    {
        if (value is null) _items.Remove(name);
        else _items[name] = value;
    }

    internal void SetNull(string name) => _items[name] = null!;

    public object this[string key] => _items[key];
    public IEnumerable<string> Keys => _items.Keys;
    public IEnumerable<object> Values => _items.Values;
    public int Count => _items.Count;
    public bool ContainsKey(string key) => _items.ContainsKey(key);
    public bool TryGetValue(string key, [MaybeNullWhen(false)] out object value) => _items.TryGetValue(key, out value);
    public IEnumerator<KeyValuePair<string, object>> GetEnumerator() => _items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Mirrors APIM <c>context.Request.MatchedParameters</c>.</summary>
public sealed class ParameterCollection : IReadOnlyDictionary<string, string>
{
    private readonly Dictionary<string, string> _items;

    public ParameterCollection(IDictionary<string, string>? items = null)
        => _items = new Dictionary<string, string>(items ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);

    public string? GetValueOrDefault(string name, string? defaultValue = null)
        => _items.TryGetValue(name, out var v) ? v : defaultValue;

    public string this[string key] => _items[key];
    public IEnumerable<string> Keys => _items.Keys;
    public IEnumerable<string> Values => _items.Values;
    public int Count => _items.Count;
    public bool ContainsKey(string key) => _items.ContainsKey(key);
    public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value) => _items.TryGetValue(key, out value);
    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => _items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
