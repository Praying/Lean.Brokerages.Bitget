using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using QuantConnect.Configuration;

namespace QuantConnect.Brokerages.Bitget;

internal sealed record Settings(string Key, string Secret, string Passphrase, bool Demo)
{
    public bool Authenticated => !string.IsNullOrWhiteSpace(Key);

    internal static Dictionary<string, string> Configuration => new()
    {
        ["bitget-api-key"] = Config.Get("bitget-api-key"),
        ["bitget-api-secret"] = Config.Get("bitget-api-secret"),
        ["bitget-passphrase"] = Config.Get("bitget-passphrase"),
        ["bitget-demo"] = Config.Get("bitget-demo", "true")
    };

    internal static Settings Read(Dictionary<string, string> data)
    {
        string Get(string name) => data.GetValueOrDefault("bitget-" + name, "");
        var settings = new Settings(Get("api-key"), Get("api-secret"), Get("passphrase"),
            bool.Parse(data.GetValueOrDefault("bitget-demo", "true")));
        if (new[] { settings.Key, settings.Secret, settings.Passphrase }.Count(string.IsNullOrWhiteSpace) is 1 or 2)
            throw new ArgumentException("Provide all three Bitget credentials or none for public data.");
        return settings;
    }

    public override string ToString() => $"Bitget (demo={Demo}, authenticated={Authenticated})";
}

internal static class JsonFields
{
    internal static string Text(this JToken row, string key) => (string)row[key] ?? "";
    internal static string Required(this JToken row, string key) => row.Text(key) is { Length: > 0 } value
        ? value : throw new InvalidDataException($"Missing Bitget field: {key}");
    internal static decimal Number(this JToken row, string key) => decimal.Parse(row.Required(key), NumberStyles.Float, CultureInfo.InvariantCulture);
    internal static decimal Optional(this JToken row, string key) => row.Text(key) == "" ? 0 : row.Number(key);
    internal static string Wire(this decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
    internal static DateTime Utc(this JToken ms) => DateTimeOffset.FromUnixTimeMilliseconds((long)ms).UtcDateTime;
}

internal sealed partial class ExchangeClient : IDisposable
{
    private readonly Settings _settings;
    private readonly HttpClient _http;
    private readonly object _rateLock = new();
    private long _nextRequest;
    internal bool Authenticated => _settings.Authenticated;

    internal ExchangeClient(Settings settings, HttpMessageHandler handler = null)
    {
        _settings = settings;
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(RestUrl), Timeout = TimeSpan.FromSeconds(12)
        };
    }

    private JToken Request(string path, bool signed = false, JObject payload = null)
    {
        if (signed && !Authenticated) throw new InvalidOperationException("Bitget credentials required.");
        // Sign only after waiting. Never retry a POST blindly on timeout.
        lock (_rateLock)
        {
            var wait = _nextRequest - Environment.TickCount64;
            if (wait > 0) Thread.Sleep((int)wait);
            _nextRequest = Environment.TickCount64 + 125;
        }
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, path);
        var body = payload?.ToString(Formatting.None) ?? "";
        if (payload != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (_settings.Demo) request.Headers.Add(DemoHeader, "1");
        if (signed)
        {
            var timestamp = Timestamp(DateTimeOffset.UtcNow);
            var prehash = timestamp + request.Method.Method + path + body;
            var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_settings.Secret), Encoding.UTF8.GetBytes(prehash));
            request.Headers.Add(HeaderPrefix + "KEY", _settings.Key);
            request.Headers.Add(HeaderPrefix + "PASSPHRASE", _settings.Passphrase);
            request.Headers.Add(HeaderPrefix + "TIMESTAMP", timestamp);
            request.Headers.Add(HeaderPrefix + "SIGN", Convert.ToBase64String(hash));
        }
        using var response = _http.SendAsync(request).GetAwaiter().GetResult();
        var envelope = JObject.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        var code = envelope.Required("code");
        if (code != Success)
        {
            var detail = (envelope["data"] as JArray)?.First as JObject;
            var message = $"Bitget {code}: {envelope["msg"]} {detail?["sMsg"]}";
            if ((int)response.StatusCode >= 500 || IsAmbiguous(code) || IsAmbiguous(detail?.Text("sCode")))
                throw new HttpRequestException(message);
            throw new InvalidOperationException(message);
        }
        response.EnsureSuccessStatusCode();
        return envelope["data"] is { Type: JTokenType.Array or JTokenType.Object } data
            ? data : throw new InvalidDataException("Missing Bitget response data");
    }

    public void Dispose() => _http.Dispose();
}
