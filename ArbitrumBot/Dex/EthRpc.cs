using System.Net.Http.Json;
using System.Text.Json;

namespace ArbitrumBot.Dex;

public class EthRpc(string httpEndpoint)
{
    private readonly HttpClient _http    = new();
    private          int        _counter = 0;

    public async Task<string?> CallAsync(string to, string data)
    {
        var id = Interlocked.Increment(ref _counter);
        var body = new
        {
            jsonrpc = "2.0",
            id,
            method  = "eth_call",
            @params = new object[] { new { to, data }, "latest" }
        };

        try
        {
            var response = await _http.PostAsJsonAsync(httpEndpoint, body);
            var json     = await response.Content.ReadAsStringAsync();

            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("result", out var r) ? r.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    // Encode a 20-byte address as a 32-byte ABI word (left-padded with zeros)
    public static string EncodeAddress(string addr) =>
        addr.Replace("0x", "", StringComparison.OrdinalIgnoreCase)
            .ToLowerInvariant()
            .PadLeft(64, '0');

    // Encode a uint24 value as a 32-byte ABI word
    public static string EncodeUint24(int value) =>
        value.ToString("x").PadLeft(64, '0');

    // Decode a 32-byte ABI word as an Ethereum address (last 20 bytes)
    public static string DecodeAddress(string hex64) =>
        "0x" + hex64[24..].ToLowerInvariant();

    public static bool IsZeroAddress(string addr) =>
        string.IsNullOrEmpty(addr) ||
        addr.Replace("0x", "", StringComparison.OrdinalIgnoreCase)
            .All(c => c == '0');
}
