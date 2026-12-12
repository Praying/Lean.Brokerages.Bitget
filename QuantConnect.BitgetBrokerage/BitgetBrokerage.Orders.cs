using System.Collections.Concurrent;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Securities;

namespace QuantConnect.Brokerages.Bitget;

internal sealed record OpenOrder(Instrument Instrument, string Side, decimal Quantity, decimal Price, DateTime Time, Execution Previous);
internal sealed record Execution(string Id, string State, decimal Quantity, decimal Average, decimal Fee, string Currency, DateTime Time);

public sealed partial class BitgetBrokerage
{
    private sealed record Tracked(Order Order, Instrument Instrument, Execution Previous);
    private readonly ConcurrentDictionary<string, Tracked> _tracked = new();

    public override List<CashAmount> GetCashBalance() => _client.Balances();
    public override List<Holding> GetAccountHoldings() => _client.Positions(Find).ToList();

    public override List<Order> GetOpenOrders()
    {
        var result = new List<Order>();
        foreach (var item in _client.Pending(Find))
        {
            // Existing executions are already reflected in the starting balances/positions.
            var remaining = item.Quantity - item.Previous.Quantity;
            if (remaining <= 0) continue;
            var side = item.Side switch { "buy" => 1, "sell" => -1, _ => throw new InvalidDataException("Invalid order side") };
            var order = new LimitOrder(item.Instrument.Symbol, side * remaining, item.Price, item.Time) { Status = OrderStatus.Submitted };
            order.BrokerId.Add(item.Previous.Id);
            _tracked.TryAdd(item.Previous.Id, new Tracked(order, item.Instrument, item.Previous));
            result.Add(order);
        }
        return result;
    }

    public override bool PlaceOrder(Order order)
    {
        if (!IsConnected || !_client.Authenticated || order.BrokerId.Count != 0) return false;
        var error = BitgetBrokerageModel.Validate(order);
        if (error != null) { Warn(error); return false; }
        if (!_instruments.Value.TryGetValue(order.Symbol, out var instrument)) return false;
        if (order.AbsoluteQuantity < instrument.Minimum || order.AbsoluteQuantity % instrument.Step != 0 ||
            order is LimitOrder limit && (limit.LimitPrice <= 0 || limit.LimitPrice % instrument.Tick != 0 ||
                limit.LimitPrice * order.AbsoluteQuantity < instrument.MinValue))
        {
            Warn("Order violates Bitget price, size or notional rules.");
            return false;
        }
        var clientId = Guid.NewGuid().ToString("N");
        string id;
        try { id = _client.Place(instrument, order, clientId); }
        catch (InvalidOperationException ex) { Warn(ex.Message); return false; }
        catch (Exception ex)
        {
            // A dropped response does not mean the order failed. Resolve by client ID, never resubmit.
            try { id = ExchangeClient.Snapshot(_client.Detail(instrument, clientId, true), instrument).Id; }
            catch (Exception)
            {
                OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Error, -1,
                    $"Bitget order outcome unknown ({ex.GetType().Name}); reconcile client ID {clientId} before trading again."));
                return false;
            }
        }
        order.BrokerId.Add(id);
        OnOrderEvent(new OrderEvent(order, DateTime.UtcNow, OrderFee.Zero) { Status = OrderStatus.Submitted });
        _tracked[id] = new Tracked(order, instrument, new Execution(id, "new", 0, 0, 0, "", DateTime.MinValue));
        return true;
    }

    public override bool UpdateOrder(Order order) => false;

    public override bool CancelOrder(Order order)
    {
        if (!IsConnected || !_client.Authenticated || order.BrokerId.Count != 1 ||
            !_instruments.Value.TryGetValue(order.Symbol, out var instrument)) return false;
        // Cancellation acknowledgment is not final; a last fill can race the request.
        try { return _client.Cancel(instrument, order.BrokerId[0]); }
        catch (Exception ex) { Warn($"Bitget cancel failed: {ex.Message}"); return false; }
    }

    private async Task MonitorOrdersAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(750, token);
            foreach (var (id, tracked) in _tracked)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    // During startup LEAN assigns its own ID after GetOpenOrders returns.
                    var order = _orders == null ? tracked.Order : _orders.GetOrdersByBrokerageId(id).SingleOrDefault();
                    if (order == null) continue;
                    var row = _client.Detail(tracked.Instrument, id);
                    var next = ExchangeClient.Snapshot(row, tracked.Instrument);
                    if (next.Time < tracked.Previous.Time) continue;
                    var events = Changes(order, tracked.Previous, next);
                    if (events.Count != 0) OnOrderEvents(events);
                    if (events.LastOrDefault()?.Status is OrderStatus.Canceled or OrderStatus.Filled or OrderStatus.Invalid)
                        _tracked.TryRemove(id, out _);
                    else _tracked[id] = tracked with { Previous = next };
                }
                catch (Exception ex) { Warn($"Bitget order {id} reconciliation failed: {ex.Message}"); }
            }
        }
    }

    internal static List<OrderEvent> Changes(Order order, Execution previous, Execution next)
    {
        var events = new List<OrderEvent>();
        var delta = next.Quantity - previous.Quantity;
        if (next.Id != previous.Id || delta < 0 || delta > 0 && next.Average <= 0 ||
            next.State is not ("new" or "live" or "partially_filled" or "filled" or "canceled" or "cancelled" or "mmp_canceled" or "rejected"))
            throw new InvalidDataException("Invalid cumulative Bitget execution");
        if (delta > 0)
        {
            var fee = next.Fee - previous.Fee;
            var price = (next.Quantity * next.Average - previous.Quantity * previous.Average) / delta;
            events.Add(new OrderEvent(order, next.Time, fee == 0 ? OrderFee.Zero : new OrderFee(new CashAmount(fee, next.Currency)))
            {
                Status = next.State == "filled" ? OrderStatus.Filled : OrderStatus.PartiallyFilled,
                FillQuantity = Math.Sign(order.Quantity) * delta, FillPrice = price, FillPriceCurrency = "USDT"
            });
        }
        if (next.State == "filled" && delta == 0 && previous.State != "filled")
            throw new InvalidDataException("Bitget reported a completed order without a final execution");
        if (next.State is "canceled" or "cancelled" or "mmp_canceled" or "rejected")
            events.Add(new OrderEvent(order, next.Time, OrderFee.Zero) { Status = next.State == "rejected" ? OrderStatus.Invalid : OrderStatus.Canceled });
        return events;
    }
}
