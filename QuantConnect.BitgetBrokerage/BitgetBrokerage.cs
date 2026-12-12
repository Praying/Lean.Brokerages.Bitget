using NodaTime;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Packets;
using QuantConnect.Securities;

namespace QuantConnect.Brokerages.Bitget;

[BrokerageFactory(typeof(BitgetBrokerageFactory))]
public sealed partial class BitgetBrokerage : Brokerage, IDataQueueHandler, IDataQueueUniverseProvider
{
    private readonly BitgetSymbolMapper _mapper = new();
    private readonly ExchangeClient _client;
    private readonly IOrderProvider _orders;
    private readonly object _lifecycle = new();
    private IDataAggregator _aggregator;
    private CancellationTokenSource _stop;
    private Task _workers;
    private readonly Lazy<Dictionary<Symbol, Instrument>> _instruments;
    private readonly Lazy<Dictionary<(string Id, bool Spot), Instrument>> _byId;
    public override bool IsConnected => _stop is { IsCancellationRequested: false } && _workers is { IsCompleted: false };

    // Public data consumers must not accidentally acquire trading permissions from local config.
    public BitgetBrokerage() : this(new ExchangeClient(new Settings("", "", "", false))) { }

    internal BitgetBrokerage(ExchangeClient client, IDataAggregator aggregator = null, IOrderProvider orders = null)
        : base(nameof(BitgetBrokerage))
    {
        AccountBaseCurrency = "USDT";
        _client = client;
        _orders = orders;
        _aggregator = aggregator;
        _instruments = new(() => _client.Instruments(_mapper).ToDictionary(i => i.Symbol));
        _byId = new(() => _instruments.Value.Values.ToDictionary(i => (i.Id, i.Spot)));
    }

    private Instrument Find(string id, bool spot) => _byId.Value.TryGetValue((id, spot), out var instrument)
        ? instrument : throw new NotSupportedException($"Unsupported Bitget instrument: {id}");

    public override void Connect()
    {
        lock (_lifecycle)
        {
            if (IsConnected) return;
            if (_client.Authenticated) _client.CheckAccount();
            var symbols = SymbolPropertiesDatabase.FromDataFolder();
            var hours = MarketHoursDatabase.FromDataFolder();
            if (_instruments.Value.Count == 0) throw new InvalidDataException("No supported Bitget instruments.");
            foreach (var type in new[] { SecurityType.Crypto, SecurityType.CryptoFuture })
                hours.SetEntryAlwaysOpen("bitget", null, type, DateTimeZone.Utc);
            foreach (var instrument in _instruments.Value.Values)
                symbols.SetEntry("bitget", instrument.Symbol.Value, instrument.Symbol.SecurityType, instrument.Properties);
            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            _workers = Task.WhenAll(Task.Run(() => StreamAsync(token)),
                _client.Authenticated ? Task.Run(() => MonitorOrdersAsync(token)) : Task.CompletedTask);
        }
    }

    public void SetJob(LiveNodePacket job)
    {
        _aggregator ??= BitgetBrokerageFactory.Aggregator();
        Connect();
    }

    public override void Disconnect()
    {
        lock (_lifecycle)
        {
            if (_stop == null) return;
            _stop.Cancel();
            try { _workers.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            finally { _stop.Dispose(); _stop = null; }
        }
    }

    public override void Dispose()
    {
        Disconnect();
        _client.Dispose();
        base.Dispose();
    }

    public bool CanPerformSelection() => IsConnected;
    public IEnumerable<Symbol> LookupSymbols(Symbol symbol, bool includeExpired, string securityCurrency = null) =>
        _instruments.Value.Keys.Where(s => s.ID.Market == symbol.ID.Market && s.SecurityType == symbol.SecurityType &&
            (securityCurrency == null || securityCurrency == "USDT") && s.Value.StartsWith(symbol.Value, StringComparison.Ordinal));

    public override IEnumerable<BaseData> GetHistory(Data.HistoryRequest request) => request.TickType == TickType.Trade &&
        request.DataType.IsAssignableFrom(typeof(TradeBar)) ? GetBars(request.Symbol, request.Resolution, request.StartTimeUtc, request.EndTimeUtc) : null;

    public IEnumerable<TradeBar> GetBars(Symbol symbol, Resolution resolution, DateTime startUtc, DateTime endUtc)
    {
        if (!BitgetSymbolMapper.Supports(symbol) || resolution is not (Resolution.Minute or Resolution.Hour or Resolution.Daily))
            yield break;
        if (endUtc > DateTime.UtcNow) endUtc = DateTime.UtcNow;
        if (startUtc >= endUtc || !_instruments.Value.TryGetValue(symbol, out var instrument)) yield break;
        var period = resolution.ToTimeSpan();
        var start = startUtc.RoundUp(period);
        var end = endUtc.RoundDown(period);
        // Both venues page backwards from an exclusive end. Bounded windows let LEAN stream oldest first.
        while (start < end)
        {
            var until = start.AddTicks(Math.Min(100 * period.Ticks, (end - start).Ticks));
            var ms = new DateTimeOffset(until, TimeSpan.Zero).ToUnixTimeMilliseconds();
            foreach (var bar in _client.Candles(instrument, resolution, ms)
                .Where(b => b.Time >= start && b.EndTime <= until).DistinctBy(b => b.Time).OrderBy(b => b.Time))
                yield return bar;
            start = until;
        }
    }

    private void Warn(string message) => OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, -1, message));
}
