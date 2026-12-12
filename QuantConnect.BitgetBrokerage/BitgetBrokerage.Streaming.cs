using System.Net.WebSockets;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using QuantConnect.Data;

namespace QuantConnect.Brokerages.Bitget;

public sealed partial class BitgetBrokerage
{
    private readonly object _feedLock = new();
    private readonly HashSet<SubscriptionDataConfig> _subscriptions = new();

    public IEnumerator<BaseData> Subscribe(SubscriptionDataConfig dataConfig, EventHandler newDataAvailableHandler)
    {
        if (!BitgetSymbolMapper.Supports(dataConfig.Symbol) || dataConfig.TickType is not (TickType.Trade or TickType.Quote) ||
            !_instruments.Value.ContainsKey(dataConfig.Symbol)) return null;
        lock (_feedLock)
        {
            var enumerator = _aggregator.Add(dataConfig, newDataAvailableHandler);
            _subscriptions.Add(dataConfig);
            return enumerator;
        }
    }

    public void Unsubscribe(SubscriptionDataConfig dataConfig)
    {
        lock (_feedLock)
        {
            if (_subscriptions.Remove(dataConfig)) _aggregator.Remove(dataConfig);
        }
    }

    private HashSet<string> Topics()
    {
        lock (_feedLock)
            return _subscriptions.Select(c => ExchangeClient.Topic(_instruments.Value[c.Symbol], c.TickType).ToString(Formatting.None)).ToHashSet();
    }

    private async Task StreamAsync(CancellationToken token)
    {
        var retry = 1;
        while (!token.IsCancellationRequested)
        {
            if (Topics().Count == 0) { await Task.Delay(250, token); continue; }
            using var socket = new ClientWebSocket();
            using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                session.CancelAfter(TimeSpan.FromSeconds(15));
                await socket.ConnectAsync(_client.SocketUrl, session.Token);
                session.CancelAfter(Timeout.Infinite);
                var receive = ReceiveAsync(socket, session.Token);
                try
                {
                    var active = new HashSet<string>();
                    var lastPing = Environment.TickCount64;
                    while (!receive.IsCompleted)
                    {
                        var desired = Topics();
                        if (desired.Count == 0) break;
                        await SendTopics(socket, "unsubscribe", active.Except(desired), session.Token);
                        await SendTopics(socket, "subscribe", desired.Except(active), session.Token);
                        active = desired;
                        if (Environment.TickCount64 - lastPing >= 15000)
                        {
                            await socket.SendAsync("ping"u8.ToArray(), WebSocketMessageType.Text, true, session.Token);
                            lastPing = Environment.TickCount64;
                            retry = 1;
                        }
                        await Task.Delay(500, session.Token);
                    }
                }
                finally
                {
                    var stopped = receive.IsCompleted;
                    session.Cancel();
                    try { await receive; }
                    catch (OperationCanceledException) when (!stopped || token.IsCancellationRequested) { }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Warn($"Bitget public feed disconnected: {ex.Message}. Retrying in {retry}s.");
                await Task.Delay(TimeSpan.FromSeconds(retry), token);
                retry = Math.Min(30, retry * 2);
            }
            catch (Exception) when (token.IsCancellationRequested) { return; }
        }
    }

    private async Task ReceiveAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16384];
        using var frame = new MemoryStream();
        while (true)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(40));
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
                if (result.MessageType == WebSocketMessageType.Close) throw new WebSocketException("Peer closed the feed");
                frame.Write(buffer, 0, result.Count);
                if (frame.Length > 1024 * 1024) throw new InvalidDataException("Oversize feed message");
            } while (!result.EndOfMessage);
            var text = Encoding.UTF8.GetString(frame.GetBuffer(), 0, (int)frame.Length);
            frame.SetLength(0);
            if (text == "pong") continue;
            var message = JObject.Parse(text);
            if (message.Text("event") == "error") throw new InvalidDataException(message.Text("msg"));
            if (message["data"] == null) continue;
            foreach (var tick in ExchangeClient.Ticks(message, Find))
                lock (_feedLock) _aggregator.Update(tick);
        }
    }

    private static async Task SendTopics(ClientWebSocket socket, string op, IEnumerable<string> topics, CancellationToken ct)
    {
        foreach (var batch in topics.Chunk(20))
        {
            var message = new JObject { ["op"] = op, ["args"] = new JArray(batch.Select(JObject.Parse)) };
            await socket.SendAsync(Encoding.UTF8.GetBytes(message.ToString(Formatting.None)), WebSocketMessageType.Text, true, ct);
            await Task.Delay(200, ct);
        }
    }
}
