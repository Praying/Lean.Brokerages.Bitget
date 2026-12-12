using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using NodaTime;
using NUnit.Framework;
using QuantConnect.Configuration;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Orders;
using QuantConnect.Securities;

namespace QuantConnect.Brokerages.Bitget.Tests;

[TestFixture]
public sealed partial class BitgetBrokerageTests
{
    private readonly BitgetSymbolMapper _mapper = new();
    private Symbol Spot => Symbol.Create("BTCUSDT", SecurityType.Crypto, "bitget");
    private Symbol Future => Symbol.Create("BTCUSDT", SecurityType.CryptoFuture, "bitget");
    private static readonly Settings Demo = new("test-key", "test-secret", "test-pass", true);

    [OneTimeSetUp]
    public void Setup()
    {
        Config.Set("data-folder", Path.GetFullPath("../../../../Lean/Data", TestContext.CurrentContext.TestDirectory));
        Globals.Reset();
    }

    [Test]
    public void SymbolsRoundTripAndDoNotCollide()
    {
        Assert.That(Spot, Is.Not.EqualTo(Future));
        Assert.That(_mapper.GetBrokerageSymbol(Spot), Is.EqualTo("BTCUSDT"));
        Assert.That(_mapper.GetBrokerageSymbol(Future), Is.EqualTo("BTCUSDT"));
        foreach (var symbol in new[] { Spot, Future })
            Assert.That(_mapper.GetLeanSymbol(_mapper.GetBrokerageSymbol(symbol), symbol.SecurityType, "bitget"), Is.EqualTo(symbol));
        Assert.Throws<ArgumentException>(() => _mapper.GetBrokerageSymbol(Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance)));
        Assert.Throws<ArgumentException>(() => _mapper.GetLeanSymbol("BTCUSD", SecurityType.Crypto, "bitget"));
    }

    [Test]
    public void LeanDiscoversTheBrokerageFactory()
    {
        var factory = Util.Composer.Instance.Single<Interfaces.IBrokerageFactory>(f => f.BrokerageType == typeof(BitgetBrokerage));
        Assert.That(factory, Is.TypeOf<BitgetBrokerageFactory>());
    }

    [Test]
    public void FactoryRequiresCredentialsAndDefaultsToDemo()
    {
        using var factory = new BitgetBrokerageFactory();
        Assert.That(factory.GetBrokerageModel(null).DefaultMarkets[SecurityType.CryptoFuture], Is.EqualTo("bitget"));
        Assert.That(Settings.Read(new()).Demo, Is.True);
        Assert.Throws<ArgumentException>(() => Settings.Read(new() { ["bitget-api-key"] = "key" }));
        Assert.Throws<ArgumentException>(() => factory.CreateBrokerage(new Packets.LiveNodePacket { BrokerageData = new() }, null));
        Assert.That(Demo.ToString(), Does.Not.Contain("test-secret"));
    }

    [Test]
    public void UnsupportedOrderTypesAreNotReinterpreted()
    {
        Assert.That(BitgetBrokerageModel.Validate(new StopMarketOrder(Spot, 1, 10, DateTime.UtcNow)), Is.Not.Null);
        Assert.That(BitgetBrokerageModel.Validate(new MarketOrder(Future, 1, DateTime.UtcNow)), Is.Null);
        Assert.That(BitgetBrokerageModel.Validate(new MarketOrder(Spot, -1, DateTime.UtcNow)), Is.Null);
    }

    [Test]
    public void CumulativeFillsDoNotReplayAndRecoverIncrementalPrices()
    {
        var order = new LimitOrder(Future, -3, 100, DateTime.UtcNow);
        var first = new Execution("77", "partially_filled", 1, 100, .10m, "USDT", DateTime.UtcNow);
        Assert.That(BitgetBrokerage.Changes(order, first, first), Is.Empty);
        var last = first with { Quantity = 3, Average = 102, Fee = .31m, State = "filled" };
        var fill = BitgetBrokerage.Changes(order, first, last).Single();
        Assert.That(fill.FillQuantity, Is.EqualTo(-2));
        Assert.That(fill.FillPrice, Is.EqualTo(103));
        Assert.That(fill.OrderFee.Value.Amount, Is.EqualTo(.21m));
        Assert.That(fill.Status, Is.EqualTo(OrderStatus.Filled));
        Assert.Throws<InvalidDataException>(() => BitgetBrokerage.Changes(order, last, first));
    }

    [Test]
    public void FinalFillPrecedesCancel()
    {
        var order = new LimitOrder(Spot, 3, 100, DateTime.UtcNow);
        var start = new Execution("77", "live", 0, 0, 0, "", DateTime.UtcNow);
        var canceled = start with { Quantity = 2, Average = 99, State = "canceled" };
        var events = BitgetBrokerage.Changes(order, start, canceled);
        Assert.That(events.Select(e => e.Status), Is.EqualTo(new[] { OrderStatus.PartiallyFilled, OrderStatus.Canceled }));
        Assert.That(events.Sum(e => e.FillQuantity), Is.EqualTo(2));
    }

    [Test]
    public void HistoryFiltersBoundaryDuplicatesAndOrdersBars()
    {
        using var brokerage = new BitgetBrokerage(new ExchangeClient(Demo, new Handler(SpotList, SwapList,
            """[["60000","2","3","1","2","4","0","0","1"],["0","1","2","1","2","3","0","0","1"],["0","1","2","1","2","3","0","0","1"],["120000","2","2","2","2","2","0","0","1"]]""")));
        var bars = brokerage.GetBars(Spot, Resolution.Minute, DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(130)).ToList();
        Assert.That(bars.Select(b => b.Time), Is.EqualTo(new[] { DateTime.UnixEpoch, DateTime.UnixEpoch.AddMinutes(1) }));
        Assert.That(bars[0].Volume, Is.EqualTo(3));
        Assert.That(brokerage.GetBars(Spot, Resolution.Second, DateTime.UnixEpoch, DateTime.UtcNow), Is.Empty);
    }

    [Test]
    public void LifecycleSignsRequestsAndReportsFillOnlyOnce()
    {
        var handler = new Handler(Account, SpotList, SwapList, Accepted, CancelAck, Filled);
        using var brokerage = new BitgetBrokerage(new ExchangeClient(Demo, handler));
        var events = new ConcurrentQueue<OrderEvent>();
        brokerage.OrdersStatusChanged += (_, batch) => { foreach (var e in batch) events.Enqueue(e); };
        brokerage.Connect();
        brokerage.Connect();
        Assert.That(brokerage.IsConnected, Is.True);
        Assert.That(SymbolPropertiesDatabase.FromDataFolder().GetSymbolProperties("bitget", Future, SecurityType.CryptoFuture, "USD").LotSize, Is.EqualTo(.0001m));
        Assert.That(MarketHoursDatabase.FromDataFolder().GetEntry("bitget", "BTCUSDT", SecurityType.Crypto).DataTimeZone, Is.EqualTo(DateTimeZone.Utc));
        Assert.That(brokerage.PlaceOrder(new LimitOrder(Future, .00001m, 60000, DateTime.UtcNow)), Is.False);
        var order = new LimitOrder(Future, -.02m, 60000, DateTime.UtcNow);
        Assert.That(brokerage.PlaceOrder(order), Is.True);
        Assert.That(order.BrokerId.Single(), Is.EqualTo("77"));
        Assert.That(brokerage.CancelOrder(order), Is.True);
        Assert.That(SpinWait.SpinUntil(() => events.Count == 2, 5000), Is.True);
        brokerage.Disconnect();
        Assert.That(brokerage.IsConnected, Is.False);
        Assert.That(events.Select(e => e.Status), Is.EqualTo(new[] { OrderStatus.Submitted, OrderStatus.Filled }));
        Assert.That(events.Last().FillQuantity, Is.EqualTo(-.02m));
        Assert.That(events.Last().OrderFee.Value.Amount, Is.EqualTo(.5m));
        var post = handler.Requests[3];
        Assert.That(JObject.Parse(post.Body).Required(QuantityKey), Is.EqualTo(WireSize));
        Assert.That(JObject.Parse(post.Body).Required("side"), Is.EqualTo("sell"));
        foreach (var request in new[] { post, handler.Requests[5] })
        {
            var signed = request.Headers[Prefix + "TIMESTAMP"] + request.Method + request.Path + request.Body;
            var expected = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Demo.Secret), Encoding.UTF8.GetBytes(signed)));
            Assert.That(request.Headers[Prefix + "SIGN"], Is.EqualTo(expected));
            Assert.That(request.Headers[DemoHeader], Is.EqualTo("1"));
            Assert.That(request.Headers[Prefix + "PASSPHRASE"], Is.EqualTo(Demo.Passphrase));
        }
    }

    [Test]
    public void BalancesAndShortPositionsAreNotDoubleCounted()
    {
        using var brokerage = new BitgetBrokerage(new ExchangeClient(Demo, new Handler(Balance, Position, SpotList, SwapList)));
        Assert.That(brokerage.GetCashBalance().Single().Amount, Is.EqualTo(125m));
        var position = brokerage.GetAccountHoldings().Single();
        Assert.That(position.Symbol, Is.EqualTo(Future));
        Assert.That(position.Quantity, Is.EqualTo(-.02m));
        Assert.That(position.MarketValue, Is.EqualTo(-1200m));
    }

    [Test]
    public void ExistingPartialOrderOnlyImportsRemainingSize()
    {
        using var brokerage = new BitgetBrokerage(new ExchangeClient(Demo, new Handler(Pending, SpotList, SwapList)));
        var order = (LimitOrder)brokerage.GetOpenOrders().Single();
        Assert.That(order.BrokerId.Single(), Is.EqualTo("77"));
        Assert.That(order.Quantity, Is.EqualTo(-.02m));
        Assert.That(order.LimitPrice, Is.EqualTo(60000m));
        Assert.That(order.Symbol, Is.EqualTo(Future));
    }

    [Test]
    public void LostAcknowledgmentLooksUpClientIdWithoutReposting()
    {
        var handler = new Handler(Account, SpotList, SwapList, null, Filled, Filled);
        using var brokerage = new BitgetBrokerage(new ExchangeClient(Demo, handler));
        brokerage.Connect();
        var order = new MarketOrder(Future, .02m, DateTime.UtcNow);
        Assert.That(brokerage.PlaceOrder(order), Is.True);
        brokerage.Disconnect();
        Assert.That(order.BrokerId.Single(), Is.EqualTo("77"));
        var post = handler.Requests.Single(r => r.Method == "POST");
        var clientId = JObject.Parse(post.Body).Required(ClientIdKey);
        Assert.That(handler.Requests[4].Path, Does.Contain(clientId));
    }

    [Test]
    public void RefusesUnsupportedAccountModeBeforeTrading()
    {
        var handler = new Handler(HedgeMode);
        using var brokerage = new BitgetBrokerage(new ExchangeClient(Demo, handler));
        Assert.Throws<NotSupportedException>(() => brokerage.Connect());
        Assert.That(brokerage.IsConnected, Is.False);
        Assert.That(handler.Requests.Single().Method, Is.EqualTo("GET"));
    }

    private sealed record Sent(string Method, string Path, string Body, Dictionary<string, string> Headers);
    private sealed class Handler(params string[] replies) : HttpMessageHandler
    {
        public List<Sent> Requests { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(token);
            Requests.Add(new Sent(request.Method.Method, request.RequestUri.PathAndQuery, body,
                request.Headers.ToDictionary(h => h.Key, h => h.Value.Single(), StringComparer.OrdinalIgnoreCase)));
            var reply = replies[Requests.Count - 1];
            if (reply == null) throw new HttpRequestException("Lost response");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"code\":\"{Code}\",\"data\":{reply}}}")
            };
        }
    }

    [Test, Explicit("Requires public Bitget internet access; no trading credentials")]
    public void PublicMarketData()
    {
        var feed = new Feed();
        using var brokerage = new BitgetBrokerage(new ExchangeClient(new Settings("", "", "", false)), feed);
        brokerage.Message += (_, e) => TestContext.Progress.WriteLine(e.ToString());
        brokerage.Connect();
        var subscriptions = new List<SubscriptionDataConfig>();
        foreach (var symbol in new[] { Spot, Future })
        {
            var end = DateTime.UtcNow.RoundDown(TimeSpan.FromMinutes(1)).AddMinutes(-10);
            var history = brokerage.GetBars(symbol, Resolution.Minute, end.AddMinutes(-105), end).ToList();
            Assert.That(history.Count, Is.EqualTo(105));
            Assert.That(history.Last().EndTime, Is.EqualTo(end));
            foreach (var type in new[] { TickType.Quote, TickType.Trade })
            {
                var config = new SubscriptionDataConfig(typeof(Tick), symbol, Resolution.Tick, DateTimeZone.Utc, DateTimeZone.Utc,
                    false, true, false, tickType: type);
                subscriptions.Add(config);
                Assert.That(brokerage.Subscribe(config, null), Is.Not.Null);
            }
        }
        Assert.That(SpinWait.SpinUntil(() => feed.Seen.Count == 4, 40000), Is.True, string.Join(", ", feed.Seen.Keys));
        foreach (var config in subscriptions) brokerage.Unsubscribe(config);
        brokerage.Disconnect();
    }

    private sealed class Feed : IDataAggregator
    {
        public ConcurrentDictionary<(SecurityType, TickType), Tick> Seen { get; } = new();
        public void Initialize(DataAggregatorInitializeParameters parameters) { }
        public IEnumerator<BaseData> Add(SubscriptionDataConfig config, EventHandler handler) => Enumerable.Empty<BaseData>().GetEnumerator();
        public bool Remove(SubscriptionDataConfig config) => true;
        public void Update(BaseData data)
        {
            if (data is Tick tick && tick.Value > 0) Seen[(tick.Symbol.SecurityType, tick.TickType)] = tick;
        }
        public void Dispose() { }
    }
}
