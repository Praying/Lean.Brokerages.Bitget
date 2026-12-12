using NUnit.Framework;
using QuantConnect.Orders;

namespace QuantConnect.Brokerages.Bitget.Tests;

public sealed partial class BitgetBrokerageTests
{
    private const string Prefix = "ACCESS-", DemoHeader = "paptrading", Code = "00000", QuantityKey = "qty", WireSize = "0.02";
    private const string ClientIdKey = "clientOid";
    private const string HedgeMode = """{"accountMode":"unified","holdMode":"hedge_mode"}""";
    private const string Account = """{"accountMode":"unified","holdMode":"one_way_mode"}""";
    private const string SpotList = """[{"status":"online","symbolType":"crypto","baseCoin":"BTC","quoteCoin":"USDT","symbol":"BTCUSDT","pricePrecision":"2","quantityPrecision":"6","minOrderQty":"0","minOrderAmount":"1"}]""";
    private const string SwapList = """[{"status":"online","symbolType":"crypto","baseCoin":"BTC","quoteCoin":"USDT","symbol":"BTCUSDT","type":"perpetual","priceMultiplier":"0.1","quantityMultiplier":"0.0001","minOrderQty":"0.0001","minOrderAmount":"5"}]""";
    private const string Accepted = """{"orderId":"77"}""";
    private const string CancelAck = Accepted;
    private const string Filled = """{"orderId":"77","orderStatus":"filled","cumExecQty":"0.02","avgPrice":"60000","feeDetail":[{"fee":"0.5","feeCoin":"USDT"}],"updatedTime":"1700000000000"}""";
    private const string Pending = """{"list":[{"orderId":"77","category":"USDT-FUTURES","symbol":"BTCUSDT","orderType":"limit","side":"sell","orderStatus":"partially_filled","qty":"0.03","cumExecQty":"0.01","price":"60000","avgPrice":"60001","feeDetail":[{"feeCoin":"USDT","fee":"0.1"}],"createdTime":"1699999999000","updatedTime":"1700000000000"}]}""";
    private const string Balance = """{"assets":[{"coin":"USDT","balance":"125","equity":"126"}]}""";
    private const string Position = """{"list":[{"symbol":"BTCUSDT","total":"0.02","posSide":"short","holdMode":"one_way_mode","markPrice":"60000","avgPrice":"60001"}]}""";

    [Test]
    public void SpotMarketBuyCannotSilentlySpendQuoteUnits()
    {
        Assert.That(BitgetBrokerageModel.Validate(new MarketOrder(Spot, .01m, DateTime.UtcNow)), Does.Contain("quote currency"));
    }
}
