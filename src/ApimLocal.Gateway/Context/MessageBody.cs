using System.Text;
using System.Xml.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ApimLocal.Context;

/// <summary>
/// Mirrors APIM <c>IMessageBody</c>. Like APIM, calling <see cref="As{T}"/> without
/// <c>preserveContent: true</c> consumes the body, so a later <c>forward-request</c> sends an
/// empty body. That behavior is intentional: it surfaces the same bug locally that you'd hit in Azure.
/// </summary>
public sealed class MessageBody
{
    private byte[] _content;

    public MessageBody(byte[]? content) => _content = content ?? Array.Empty<byte>();

    internal byte[] Raw => _content;

    internal bool WasConsumed { get; private set; }

    internal void Replace(byte[] content)
    {
        _content = content;
        WasConsumed = false;
    }

    public T As<T>(bool preserveContent = false)
    {
        var bytes = _content;
        if (!preserveContent)
        {
            _content = Array.Empty<byte>();
            WasConsumed = true;
        }

        if (typeof(T) == typeof(byte[])) return (T)(object)bytes;

        var text = Encoding.UTF8.GetString(bytes);
        object result = typeof(T) switch
        {
            var t when t == typeof(string) => text,
            var t when t == typeof(JObject) => JObject.Parse(text),
            var t when t == typeof(JArray) => JArray.Parse(text),
            var t when t == typeof(JToken) => JToken.Parse(text),
            var t when t == typeof(XDocument) => XDocument.Parse(text),
            var t when t == typeof(XElement) || t == typeof(XNode) => XElement.Parse(text),
            _ => JsonConvert.DeserializeObject<T>(text)!,
        };
        return (T)result;
    }

    public IDictionary<string, IList<string>> AsFormUrlEncodedContent(bool preserveContent = false)
    {
        var text = As<string>(preserveContent);
        var result = new Dictionary<string, IList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(parts[0].Replace('+', ' '));
            var value = parts.Length > 1 ? Uri.UnescapeDataString(parts[1].Replace('+', ' ')) : string.Empty;
            if (!result.TryGetValue(key, out var list)) result[key] = list = new List<string>();
            list.Add(value);
        }
        return result;
    }
}
