using System.Globalization;
using Newtonsoft.Json.Linq;
using QuantConnect.Data.Market;
using QuantConnect.Orders;
using QuantConnect.Securities;

namespace QuantConnect.Brokerages.Bitget;

internal sealed partial class ExchangeClient
{
    private const string RestUrl = "https://api.bitget.com";
    private const string HeaderPrefix = "ACCESS-";
    private const string DemoHeader = "paptrading";
    private static bool IsAmbiguous(string code) => code is "40010" or "40725" or "45001";
    private const string Success = "00000";
    internal Uri SocketUrl => new(_settings.Demo ? "wss://wspap.bitget.com/v3/ws/public" : "wss://ws.bitget.com/v3/ws/public");
    private static string Timestamp(DateTimeOffset now) => now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
    private static string Category(Instrument instrument) => instrument.Spot ? "SPOT" : "USDT-FUTURES";

    internal void CheckAccount()
    {
        var config = Request("/api/v3/account/settings", true);
        if (config.Required("accountMode") != "unified" || config.Required("holdMode") != "one_way_mode")
            throw new NotSupportedException("Bitget requires a unified account in one-way mode.");
    }

    private static decimal Precision(JToken row, string field) => decimal.Parse("1e-" + row.Required(field), NumberStyles.Float, CultureInfo.InvariantCulture);

    internal IEnumerable<Instrument> Instruments(BitgetSymbolMapper mapper)
    {
        foreach (var kind in new[] { "SPOT", "USDT-FUTURES" })
        {
            var spot = kind == "SPOT";
            foreach (var row in Request($"/api/v3/market/instruments?category={kind}"))
            {
                if (row.Text("status") != "online" || row.Text("quoteCoin") != "USDT" || row.Text("symbolType") != "crypto" ||
                    (!spot && row.Text("type") != "perpetual")) continue;
                var id = row.Required("symbol");
                if (!id.All(char.IsAsciiLetterOrDigit) || id != row.Required("baseCoin") + "USDT" || id != id.ToUpperInvariant()) continue;
                var tick = spot ? Precision(row, "pricePrecision") : row.Number("priceMultiplier");
                var step = spot ? Precision(row, "quantityPrecision") : row.Number("quantityMultiplier");
                var symbol = mapper.GetLeanSymbol(id, spot ? SecurityType.Crypto : SecurityType.CryptoFuture, "bitget");
                yield return new Instrument(symbol, id, 1m, tick, step, Math.Max(step, row.Number("minOrderQty")), row.Number("minOrderAmount"));
            }
        }
    }

    internal IEnumerable<TradeBar> Candles(Instrument instrument, Resolution resolution, long end)
    {
        var bar = resolution switch { Resolution.Minute => "1m", Resolution.Hour => "1H", _ => "1Dutc" };
        var path = $"/api/v3/market/history-candles?category={Category(instrument)}&symbol={instrument.Id}&interval={bar}&endTime={end}&limit=100";
        foreach (var row in Request(path))
            yield return new TradeBar(row[0].Utc(), instrument.Symbol, (decimal)row[1], (decimal)row[2],
                (decimal)row[3], (decimal)row[4], (decimal)row[5], resolution.ToTimeSpan());
    }

    internal List<CashAmount> Balances() => Request("/api/v3/account/assets", true)["assets"]
        .Select(r => new CashAmount(r.Number("balance"), r.Required("coin"))).ToList();

    internal IEnumerable<Holding> Positions(Func<string, bool, Instrument> find)
    {
        foreach (var row in Request("/api/v3/position/current-position?category=USDT-FUTURES", true)["list"])
        {
            if (row.Number("total") == 0) continue;
            if (row.Required("holdMode") != "one_way_mode") throw new NotSupportedException("Hedged positions are not supported.");
            var instrument = find(row.Required("symbol"), false);
            var side = row.Required("posSide") switch { "long" => 1, "short" => -1, _ => throw new InvalidDataException("Invalid position side") };
            var quantity = side * Math.Abs(row.Number("total"));
            yield return new Holding { Symbol = instrument.Symbol, Quantity = quantity, AveragePrice = row.Number("avgPrice"),
                MarketPrice = row.Number("markPrice"), MarketValue = quantity * row.Number("markPrice"), UnrealizedPnL = row.Optional("unrealisedPnl") };
        }
    }

    internal string Place(Instrument instrument, Order order, string clientId)
    {
        var body = new JObject
        {
            ["symbol"] = instrument.Id, ["clientOid"] = clientId, ["category"] = Category(instrument),
            ["side"] = order.Quantity > 0 ? "buy" : "sell", ["orderType"] = order is LimitOrder ? "limit" : "market",
            ["qty"] = order.AbsoluteQuantity.Wire()
        };
        if (order is LimitOrder limit)
        {
            body["price"] = limit.LimitPrice.Wire();
            body["timeInForce"] = "gtc";
        }
        return Request("/api/v3/trade/place-order", true, body).Required("orderId");
    }

    internal bool Cancel(Instrument instrument, string id) => Request("/api/v3/trade/cancel-order", true,
        new JObject { ["category"] = Category(instrument), ["orderId"] = id }).Required("orderId") == id;

    internal JToken Detail(Instrument instrument, string id, bool client = false) =>
        Request($"/api/v3/trade/order-info?{(client ? "clientOid" : "orderId")}={Uri.EscapeDataString(id)}", true);

    internal IEnumerable<OpenOrder> Pending(Func<string, bool, Instrument> find)
    {
        string cursor = "";
        while (true)
        {
            var page = Request("/api/v3/trade/unfilled-orders?" + cursor + "limit=100", true);
            foreach (var row in page["list"])
            {
                if (row.Required("orderType") != "limit" || row.Required("category") is not ("SPOT" or "USDT-FUTURES"))
                    throw new NotSupportedException("Only working spot and USDT perpetual limit orders can be imported.");
                var instrument = find(row.Required("symbol"), row.Required("category") == "SPOT");
                yield return new OpenOrder(instrument, row.Required("side"), row.Number("qty"), row.Number("price"),
                    row["createdTime"].Utc(), Snapshot(row, instrument));
            }
            if (!page["list"].Any() || page.Text("cursor") == "") yield break;
            var next = "cursor=" + Uri.EscapeDataString(page.Required("cursor")) + "&";
            if (cursor == next) throw new InvalidDataException("Repeated Bitget order cursor");
            cursor = next;
        }
    }

    internal static Execution Snapshot(JToken row, Instrument instrument)
    {
        var fees = (row["feeDetail"] as JArray ?? new JArray()).Where(f => f.Optional("fee") != 0).ToList();
        if (fees.Select(f => f.Required("feeCoin")).Distinct().Count() > 1)
            throw new NotSupportedException("A single LEAN fill cannot carry fees in multiple currencies.");
        return new Execution(row.Required("orderId"), row.Required("orderStatus"), row.Number("cumExecQty"), row.Optional("avgPrice"),
            fees.Sum(f => f.Number("fee")), fees.FirstOrDefault()?.Text("feeCoin"), row["updatedTime"].Utc());
    }

    internal static JObject Topic(Instrument instrument, TickType type) => new()
    {
        ["instType"] = Category(instrument).ToLowerInvariant(), ["symbol"] = instrument.Id,
        ["topic"] = type == TickType.Trade ? "publicTrade" : "ticker"
    };

    internal static IEnumerable<Tick> Ticks(JObject message, Func<string, bool, Instrument> find)
    {
        var arg = message["arg"];
        var instrument = find(arg.Required("symbol"), arg.Required("instType") == "spot");
        foreach (var row in message["data"])
        {
            if (arg.Text("topic") == "publicTrade")
            {
                if (message.Text("action") == "update")
                    yield return new Tick(row["T"].Utc(), instrument.Symbol, "", "", row.Number("v"), row.Number("p"));
            }
            else if (row.Optional("bid1Price") > 0 && row.Optional("ask1Price") > 0)
                yield return new Tick(message["ts"].Utc(), instrument.Symbol, row.Number("bid1Size"), row.Number("bid1Price"),
                    row.Number("ask1Size"), row.Number("ask1Price"));
        }
    }
}
