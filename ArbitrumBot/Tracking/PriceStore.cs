using ArbitrumBot.Dex;
using ArbitrumBot.Models;

namespace ArbitrumBot.Tracking;

/// <summary>
/// Thread-safe in-memory store of token prices.
/// V2/V3 pools are keyed by their contract address.
/// V4 pools are keyed by their poolId (bytes32 keccak hash) in a separate dict;
/// their PoolManager address is surfaced via PoolAddresses() for WS subscriptions.
/// </summary>
public class PriceStore
{
    private readonly Dictionary<string, DexPool>         _poolByAddress = new(); // V2/V3
    private readonly Dictionary<string, DexPool>         _poolByPoolId  = new(); // V4
    private readonly Dictionary<string, TokenPriceEntry> _prices        = new();
    private readonly object _lock = new();

    public event Action<SwapEventInfo>? PriceChanged;

    // ── Registration ────────────────────────────────────────────────────────

    public void RegisterPool(DexPool pool)
    {
        lock (_lock)
        {
            if (pool.IsV4 && pool.PoolId != null)
                _poolByPoolId[pool.PoolId.ToLowerInvariant()] = pool;
            else
                _poolByAddress[pool.Address.ToLowerInvariant()] = pool;

            _prices.TryAdd(pool.TrackedSymbol, new TokenPriceEntry(pool.TrackedSymbol));
        }
    }

    public void RegisterStablecoin(string symbol)
    {
        lock (_lock)
        {
            _prices[symbol] = new TokenPriceEntry(symbol)
            {
                PriceUsd    = 1.0,
                PriceInQuote = 1.0,
                QuoteIsUsd  = true,
                DexName     = "Stable",
                LastUpdated = DateTime.Now,
            };
        }
    }

    // ── Initial price (from eth_call at startup) ─────────────────────────

    public void SetInitialPrice(string symbol, double priceInQuote, DexPool pool)
    {
        lock (_lock)
        {
            if (!_prices.TryGetValue(symbol, out var entry))
                _prices[symbol] = entry = new TokenPriceEntry(symbol);

            entry.PriceInQuote = priceInQuote;
            entry.QuoteIsUsd   = pool.QuoteIsUsd;
            entry.DexName      = pool.DexName;
            entry.PriceUsd     = pool.QuoteIsUsd
                ? priceInQuote
                : priceInQuote * WethUsdPrice();
            entry.LastUpdated  = DateTime.Now;
        }
    }

    // ── Event-driven update (from WebSocket log) ─────────────────────────

    /// <param name="key">Pool address for V2/V3; poolId (bytes32 hex) for V4.</param>
    public bool TryUpdateFromEvent(string key, double newPriceInQuote)
    {
        SwapEventInfo info;

        lock (_lock)
        {
            var lower = key.ToLowerInvariant();
            var pool  = _poolByAddress.TryGetValue(lower, out var p1) ? p1
                      : _poolByPoolId .TryGetValue(lower, out var p2) ? p2
                      : null;

            if (pool == null) return false;
            if (!_prices.TryGetValue(pool.TrackedSymbol, out var entry)) return false;

            entry.PriceInQuote = newPriceInQuote;
            entry.PriceUsd     = pool.QuoteIsUsd
                ? newPriceInQuote
                : newPriceInQuote * WethUsdPrice();
            entry.LastUpdated  = DateTime.Now;

            if (pool.TrackedSymbol == "WETH" && pool.QuoteIsUsd)
                PropagateWethPrice(newPriceInQuote);

            // Snapshot inside the lock so the event handler sees a consistent value.
            info = new SwapEventInfo(pool, pool.TrackedSymbol, newPriceInQuote,
                                     entry.PriceUsd, pool.QuoteIsUsd, entry.LastUpdated);
        }

        PriceChanged?.Invoke(info);
        return true;
    }

    // ── Accessors ─────────────────────────────────────────────────────────

    /// <summary>Look up a V2/V3 pool by its contract address.</summary>
    public DexPool? GetPool(string poolAddress) =>
        _poolByAddress.TryGetValue(poolAddress.ToLowerInvariant(), out var p) ? p : null;

    /// <summary>Look up a V4 pool by its poolId (bytes32 keccak hash).</summary>
    public DexPool? GetPoolByPoolId(string poolId) =>
        _poolByPoolId.TryGetValue(poolId.ToLowerInvariant(), out var p) ? p : null;

    public IReadOnlyList<TokenPriceEntry> Snapshot()
    {
        lock (_lock) { return [.._prices.Values]; }
    }

    /// <summary>
    /// Returns the set of contract addresses to subscribe to in eth_subscribe.
    /// V2/V3: individual pool addresses. V4: the shared PoolManager address (deduplicated).
    /// </summary>
    public IReadOnlyList<string> PoolAddresses()
    {
        lock (_lock)
        {
            var addrs = new HashSet<string>(_poolByAddress.Keys);
            foreach (var pool in _poolByPoolId.Values)
                addrs.Add(pool.Address.ToLowerInvariant()); // PoolManager, deduplicated
            return [..addrs];
        }
    }

    // ── Internals (called inside lock) ───────────────────────────────────

    private double WethUsdPrice() =>
        _prices.TryGetValue("WETH", out var w) ? w.PriceUsd : 0;

    private void PropagateWethPrice(double wethUsd)
    {
        var allPools = _poolByAddress.Values.Concat(_poolByPoolId.Values);
        foreach (var (_, pool) in allPools
                     .Where(p => !p.QuoteIsUsd)
                     .Select(p => (p.TrackedSymbol, p))
                     .DistinctBy(t => t.TrackedSymbol))
        {
            if (_prices.TryGetValue(pool.TrackedSymbol, out var e) && e.PriceInQuote > 0)
                e.PriceUsd = e.PriceInQuote * wethUsd;
        }
    }
}
