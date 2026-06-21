using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ArbitrumBot.Dex;

namespace ArbitrumBot.Tracking;

/// <summary>
/// Connects to Infura via WebSocket and subscribes to eth_subscribe logs
/// for all tracked pool addresses. Decodes each Swap event and pushes
/// updated prices into PriceStore.
///
/// V2/V3 events arrive from individual pool contracts and are routed by address.
/// V4 events arrive from the shared PoolManager; the poolId is in topics[1].
/// </summary>
public class EventListener(string wsUrl, PriceStore store)
{
    public async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ConnectAndListenAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"\n[WS] Disconnected: {ex.Message}. Reconnecting in 3 s...");
                try { await Task.Delay(3000, ct); } catch { break; }
            }
        }
    }

    private async Task ConnectAndListenAsync(CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(wsUrl), ct);

        await SendAsync(ws, BuildSubscribeMessage(), ct);

        var buffer = new byte[65536];
        var ms     = new MemoryStream();

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            WebSocketReceiveResult result;
            try { result = await ws.ReceiveAsync(buffer, ct); }
            catch (OperationCanceledException) { break; }

            if (result.MessageType == WebSocketMessageType.Close) break;

            ms.Write(buffer, 0, result.Count);

            if (result.EndOfMessage)
            {
                ProcessMessage(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
                ms.SetLength(0);
            }
        }
    }

    private string BuildSubscribeMessage()
    {
        var addresses = string.Join(",", store.PoolAddresses().Select(a => $"\"{a}\""));
        var topics    = $"[\"{SwapEventParser.V3SwapTopic}\"," +
                        $"\"{SwapEventParser.PancakeSwapV3SwapTopic}\"," +
                        $"\"{SwapEventParser.V2SwapTopic}\"," +
                        $"\"{SwapEventParser.V4SwapTopic}\"]";

        return $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"eth_subscribe\","
             + $"\"params\":[\"logs\",{{\"address\":[{addresses}],\"topics\":[{topics}]}}]}}";
    }

    private void ProcessMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root      = doc.RootElement;

            if (root.TryGetProperty("id", out _)) return; // subscription confirmation

            if (!root.TryGetProperty("params", out var prm)) return;
            if (!prm.TryGetProperty("result", out var log)) return;

            var poolAddress = log.TryGetProperty("address", out var a) ? a.GetString() ?? "" : "";
            var topics      = log.TryGetProperty("topics",  out var t) ? t : default;
            var data        = log.TryGetProperty("data",    out var d) ? d.GetString() ?? "" : "";

            if (string.IsNullOrEmpty(poolAddress) || topics.ValueKind != JsonValueKind.Array) return;

            var topic0 = topics[0].GetString() ?? "";

            double newPrice;
            string updateKey;

            if (topic0.Equals(SwapEventParser.V4SwapTopic, StringComparison.OrdinalIgnoreCase))
            {
                // V4: poolId is in topics[1] (indexed PoolId parameter)
                if (topics.GetArrayLength() < 2) return;
                var poolId = topics[1].GetString() ?? "";
                var pool   = store.GetPoolByPoolId(poolId);
                if (pool == null) return;

                newPrice  = SwapEventParser.ParseV4Swap(data, pool);
                updateKey = poolId;
            }
            else
            {
                // V3 / V2: routed by the emitting contract address
                var pool = store.GetPool(poolAddress);
                if (pool == null) return;

                // PancakeSwap V3 has the same data layout as Uniswap V3 (sqrtPriceX96 at data[128..192])
                bool isV3Like = topic0.Equals(SwapEventParser.V3SwapTopic,           StringComparison.OrdinalIgnoreCase)
                             || topic0.Equals(SwapEventParser.PancakeSwapV3SwapTopic, StringComparison.OrdinalIgnoreCase);

                newPrice = isV3Like
                    ? SwapEventParser.ParseV3Swap(data, pool)
                    : topic0.Equals(SwapEventParser.V2SwapTopic, StringComparison.OrdinalIgnoreCase)
                        ? SwapEventParser.ParseV2Swap(data, pool)
                        : -1;
                updateKey = poolAddress;
            }

            if (newPrice > 0)
                store.TryUpdateFromEvent(updateKey, newPrice);
        }
        catch
        {
            // Ignore malformed messages
        }
    }

    private static Task SendAsync(ClientWebSocket ws, string msg, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(msg), WebSocketMessageType.Text, true, ct);
}
