using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ArbitrumBot.Data;

/// <summary>
/// Fetches DEX pool metadata from Bitquery's V2 streaming API using OAuth2.
/// Set BITQUERY_CLIENT_ID and BITQUERY_CLIENT_SECRET environment variables.
/// </summary>
public sealed class BitqueryClient(string clientId, string clientSecret)
{
    private const string OAuthEndpoint = "https://oauth2.bitquery.io/oauth2/token";
    private const string GqlEndpoint   = "https://streaming.bitquery.io/eap";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private string?  _token;
    private DateTime _tokenExpiry = DateTime.MinValue;

    public async Task<List<PoolRecord>> FetchPoolsAsync(CancellationToken ct = default)
    {
        await RefreshTokenIfNeededAsync(ct);

        // Three parallel queries — ensures all major DEXes are covered even when their pools
        // rank below the top-400 cutoff by overall Arbitrum volume.
        // 1. Top-400 by volume (no DEX filter) — catches Uniswap V3/V2, possibly others.
        // 2. Top-150 PancakeSwap-specific — PCS may use "PancakeSwap" or "Pancakeswap".
        // 3. Top-150 SushiSwap-specific    — SushiSwap may use "Sushiswap", "Sushi", or "SushiSwap".
        var mainTask  = PostQueryAsync(BuildQuery(limit: 400, familyFilter: null),                              ct);
        var pcsTask   = PostQueryAsync(BuildQuery(limit: 150, familyFilter: "PancakeSwap,Pancakeswap"),         ct);
        var sushiTask = PostQueryAsync(BuildQuery(limit: 150, familyFilter: "Sushiswap,Sushi,SushiSwap,SushiSwap V2,SushiSwap V3"), ct);

        string[] jsons;
        try { jsons = await Task.WhenAll(mainTask, pcsTask, sushiTask); }
        catch (TaskCanceledException) { throw new TimeoutException("Bitquery request timed out after 60 s."); }

        var main  = ParseResponse(jsons[0]);
        var pcs   = ParseResponse(jsons[1]);
        var sushi = ParseResponse(jsons[2]);

        var seen = new HashSet<string>(main.Select(p => p.PoolAddress), StringComparer.OrdinalIgnoreCase);
        var extraPcs   = pcs  .Where(p => seen.Add(p.PoolAddress)).ToList();
        var extraSushi = sushi.Where(p => seen.Add(p.PoolAddress)).ToList();
        return [..main, ..extraPcs, ..extraSushi];
    }

    private async Task<string> PostQueryAsync(string query, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { query });
        using var req = new HttpRequestMessage(HttpMethod.Post, GqlEndpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);

        var resp = await _http.SendAsync(req, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            var preview = json.Length > 300 ? json[..300] : json;
            throw new HttpRequestException($"Bitquery HTTP {(int)resp.StatusCode}: {preview}");
        }
        return json;
    }

    private async Task RefreshTokenIfNeededAsync(CancellationToken ct)
    {
        if (_token != null && DateTime.UtcNow < _tokenExpiry) return;

        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"]     = clientId,
            ["client_secret"] = clientSecret,
            ["grant_type"]    = "client_credentials",
            ["scope"]         = "api",
        });

        var resp = await _http.PostAsync(OAuthEndpoint, form, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Bitquery OAuth failed ({(int)resp.StatusCode}). Check BITQUERY_CLIENT_ID/SECRET.\n{json[..Math.Min(200, json.Length)]}");

        using var doc = JsonDocument.Parse(json);
        var root      = doc.RootElement;

        _token = root.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("Bitquery OAuth: access_token missing.");

        var expiresIn = root.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 3600;
        _tokenExpiry  = DateTime.UtcNow.AddSeconds(expiresIn - 60);
    }

    // familyFilter: null = no filter (all DEXes); comma-separated names = server-side filter.
    // Uses .Replace() substitution to avoid doubling every { and } for GraphQL in a C# string.
    private static string BuildQuery(int limit, string? familyFilter)
    {
        var since = DateTime.UtcNow.AddDays(-90).ToString("yyyy-MM-dd");

        // Build the optional Trade/Dex ProtocolFamily clause
        var familyClause = familyFilter is null ? "" :
            "Trade: {Dex: {ProtocolFamily: {in: [FAMILIES]}}},\n                "
            .Replace("FAMILIES", string.Join(",", familyFilter.Split(',').Select(f => $"\"{f.Trim()}\"")));

        return """
            {
              EVM(network: arbitrum, dataset: combined) {
                DEXTradeByTokens(
                  limit: {count: LIMIT}
                  orderBy: {descendingByField: "count"}
                  where: {
                    FAMILY_CLAUSE
                    Block: {Date: {since: "SINCE_DATE"}}
                  }
                ) {
                  count
                  Trade {
                    Dex {
                      SmartContract
                      ProtocolFamily
                      ProtocolVersion
                    }
                    Currency {
                      SmartContract
                      Symbol
                      Decimals
                    }
                    Side {
                      Currency {
                        SmartContract
                        Symbol
                        Decimals
                      }
                    }
                  }
                }
              }
            }
            """
            .Replace("LIMIT",         limit.ToString())
            .Replace("SINCE_DATE",    since)
            .Replace("FAMILY_CLAUSE", familyClause);
    }

    // Prefix-based check so "SushiSwap V2", "SushiSwap V3", etc. are all accepted.
    private static bool IsKnownFamily(string family) =>
        family.StartsWith("uniswap",     StringComparison.OrdinalIgnoreCase) ||
        family.StartsWith("sushi",       StringComparison.OrdinalIgnoreCase) ||
        family.StartsWith("pancakeswap", StringComparison.OrdinalIgnoreCase) ||
        family.StartsWith("pancake",     StringComparison.OrdinalIgnoreCase);

    internal static List<PoolRecord> ParseResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root      = doc.RootElement;

        if (root.TryGetProperty("errors", out var errors))
        {
            foreach (var err in errors.EnumerateArray())
            {
                var msg = err.TryGetProperty("message", out var m) ? m.GetString() : "unknown";
                Console.WriteLine($"  [Bitquery] Warning: {msg}");
            }
        }

        if (!root.TryGetProperty("data", out var data)) return [];
        if (!data.TryGetProperty("EVM",  out var evm))  return [];
        if (!evm .TryGetProperty("DEXTradeByTokens", out var trades)) return [];

        var seen    = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var records = new List<PoolRecord>();
        var perDex  = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in trades.EnumerateArray())
        {
            try
            {
                var trade    = entry.GetProperty("Trade");
                var dex      = trade.GetProperty("Dex");
                var poolAddr = dex.GetProperty("SmartContract").GetString() ?? "";
                if (string.IsNullOrEmpty(poolAddr)) continue;

                var family  = dex.TryGetProperty("ProtocolFamily",  out var fp) ? fp.GetString() ?? "" : "";
                var version = dex.TryGetProperty("ProtocolVersion", out var vp) ? vp.GetString() ?? "" : "";
                var vNorm   = version.Trim().TrimStart('v').ToLowerInvariant();

                if (!IsKnownFamily(family.Trim())) continue;

                var currA = trade.GetProperty("Currency");
                var currB = trade.GetProperty("Side").GetProperty("Currency");
                var addrA = currA.GetProperty("SmartContract").GetString() ?? "";
                var symA  = currA.TryGetProperty("Symbol",   out var sa) ? sa.GetString() ?? "" : "";
                var decA  = currA.TryGetProperty("Decimals", out var da) ? da.GetInt32() : 18;
                var addrB = currB.GetProperty("SmartContract").GetString() ?? "";
                var symB  = currB.TryGetProperty("Symbol",   out var sb) ? sb.GetString() ?? "" : "";
                var decB  = currB.TryGetProperty("Decimals", out var db) ? db.GetInt32() : 18;
                if (string.IsNullOrEmpty(addrA) || string.IsNullOrEmpty(addrB)) continue;

                // Canonical ordering: token0 < token1 by address (matches Uniswap V3 convention)
                var aLow = addrA.Replace("0x", "").ToLowerInvariant();
                var bLow = addrB.Replace("0x", "").ToLowerInvariant();
                bool aIsToken0 = string.Compare(aLow, bLow, StringComparison.Ordinal) < 0;
                var t0Addr = (aIsToken0 ? addrA : addrB).ToLowerInvariant();
                var t1Addr = (aIsToken0 ? addrB : addrA).ToLowerInvariant();

                // V4: all trades share the singleton PoolManager address, so deduplicate by token pair.
                // PoolIngestionService will probe the PoolManager with common fee tiers to resolve
                // each pair to a real poolId (stored as pool_address in the DB for V4 pools).
                var dedupeKey = vNorm == "4" ? $"v4:{t0Addr}+{t1Addr}" : poolAddr.ToLowerInvariant();
                if (!seen.Add(dedupeKey)) continue;

                var dexName = BuildDexName(family, version);

                records.Add(new PoolRecord
                {
                    // For V4: pool_address is a placeholder resolved later via RPC probing.
                    PoolAddress    = vNorm == "4" ? dedupeKey : poolAddr.ToLowerInvariant(),
                    DexName        = dexName,
                    Token0Address  = t0Addr,
                    Token1Address  = t1Addr,
                    Token0Decimals = aIsToken0 ? decA : decB,
                    Token1Decimals = aIsToken0 ? decB : decA,
                    Token0Symbol   = aIsToken0 ? symA : symB,
                    Token1Symbol   = aIsToken0 ? symB : symA,
                });

                perDex[dexName] = perDex.GetValueOrDefault(dexName) + 1;
            }
            catch { /* skip malformed entries silently */ }
        }

        if (perDex.Count > 0)
        {
            Console.WriteLine("  Breakdown by DEX:");
            foreach (var (name, count) in perDex.OrderByDescending(kv => kv.Value))
                Console.WriteLine($"    {name,-18} {count,4} pool(s)");
        }

        return records;
    }

    private static string BuildDexName(string family, string version)
    {
        var f = family.Trim().ToLowerInvariant();
        var v = version.Trim().TrimStart('v').ToLowerInvariant(); // "v3" → "3", "3" → "3"

        // Bitquery sometimes returns "SushiSwap V3" as ProtocolFamily with no separate ProtocolVersion.
        var spaceV = f.IndexOf(" v", StringComparison.Ordinal);
        if (spaceV > 0)
        {
            if (string.IsNullOrEmpty(v)) v = f[(spaceV + 2)..].Trim();
            f = f[..spaceV];
        }

        return (f, v) switch
        {
            ("uniswap",                  "3") => "Uniswap_V3",
            ("uniswap",                  "2") => "Uniswap_V2",
            ("uniswap",                  "4") => "Uniswap_V4",
            ("sushiswap" or "sushi",     _  ) => "Sushiswap",
            ("pancakeswap" or "pancake", "3") => "PancakeSwap_V3",
            ("pancakeswap" or "pancake", "2") => "PancakeSwap_V2",
            _                                 => $"{family}_{version}".Trim('_'),
        };
    }
}
