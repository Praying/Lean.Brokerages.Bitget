using QuantConnect.Benchmarks;
using QuantConnect.Configuration;
using QuantConnect.Data;
using QuantConnect.Interfaces;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Orders.TimeInForces;
using QuantConnect.Packets;
using QuantConnect.Securities;
using QuantConnect.Util;

namespace QuantConnect.Brokerages.Bitget;

public sealed class BitgetBrokerageFactory : BrokerageFactory
{
    public BitgetBrokerageFactory() : base(typeof(BitgetBrokerage)) { }
    public override Dictionary<string, string> BrokerageData => Settings.Configuration;
    public override IBrokerageModel GetBrokerageModel(IOrderProvider orderProvider) => new BitgetBrokerageModel();

    public override IBrokerage CreateBrokerage(LiveNodePacket job, IAlgorithm algorithm)
    {
        var settings = Settings.Read(job.BrokerageData);
        if (!settings.Authenticated) throw new ArgumentException("Bitget trading requires API key, secret and passphrase.");
        var brokerage = new BitgetBrokerage(new ExchangeClient(settings), Aggregator(), algorithm.Transactions);
        Composer.Instance.AddPart<IDataQueueHandler>(brokerage);
        return brokerage;
    }

    internal static IDataAggregator Aggregator() => Composer.Instance.GetExportedValueByTypeName<IDataAggregator>(
        Config.Get("data-aggregator", "QuantConnect.Lean.Engine.DataFeeds.AggregationManager"), forceTypeNameOnExisting: false);
    public override void Dispose() { }
}

public sealed class BitgetBrokerageModel : DefaultBrokerageModel
{
    public BitgetBrokerageModel() : base(AccountType.Margin) { _ = new BitgetSymbolMapper(); }
    public override IReadOnlyDictionary<SecurityType, string> DefaultMarkets { get; } = new Dictionary<SecurityType, string>(DefaultMarketMap)
    {
        [SecurityType.Crypto] = "bitget", [SecurityType.CryptoFuture] = "bitget"
    };
    public override decimal GetLeverage(Security security) => 1m;
    public override IBuyingPowerModel GetBuyingPowerModel(Security security) => security.Type == SecurityType.Crypto
        ? new CashBuyingPowerModel() : base.GetBuyingPowerModel(security);
    public override IBenchmark GetBenchmark(SecurityManager securities) => SecurityBenchmark.CreateInstance(securities,
        Symbol.Create("BTCUSDT", SecurityType.Crypto, "bitget"));
    // Conservative sizing estimate, independent of any particular account tier. Live events use actual fees.
    public override IFeeModel GetFeeModel(Security security) => new EstimatedFeeModel();

    private sealed class EstimatedFeeModel : FeeModel
    {
        public override OrderFee GetOrderFee(OrderFeeParameters parameters)
        {
            var order = parameters.Order;
            var price = parameters.FillPrice ?? (order as LimitOrder)?.LimitPrice ?? parameters.Security.Price;
            return new OrderFee(new CashAmount(order.AbsoluteQuantity * price * 0.001m, "USDT"));
        }
    }

    internal static string Validate(Order order)
    {
        if (!BitgetSymbolMapper.Supports(order.Symbol) || order is not (LimitOrder or MarketOrder) || order.Quantity == 0 ||
            order.TimeInForce is not GoodTilCanceledTimeInForce || order.Contingency != null)
            return "Bitget supports standalone market and GTC limit orders on USDT spot and perpetuals only.";
        if (order is MarketOrder && order.SecurityType == SecurityType.Crypto && order.Quantity > 0)
            return "Bitget spot market buys require quote currency. Use a base-sized limit order.";
        return null;
    }

    public override bool CanSubmitOrder(Security security, Order order, out BrokerageMessageEvent message)
    {
        var error = Validate(order);
        message = error == null ? null : new BrokerageMessageEvent(BrokerageMessageType.Warning, -1, error);
        return error == null;
    }

    public override bool CanUpdateOrder(Security security, Order order, UpdateOrderRequest request, out BrokerageMessageEvent message)
    {
        message = new BrokerageMessageEvent(BrokerageMessageType.Warning, -1, "Cancel and replace Bitget orders instead.");
        return false;
    }
}
