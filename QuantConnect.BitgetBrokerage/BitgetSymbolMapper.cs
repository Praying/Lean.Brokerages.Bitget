using QuantConnect.Securities;

namespace QuantConnect.Brokerages.Bitget;

/// <summary>USDT spot and linear perpetual symbols share a ticker but not a security ID.</summary>
public sealed class BitgetSymbolMapper : ISymbolMapper
{
    public const string MarketName = "bitget";

    static BitgetSymbolMapper()
    {
        lock (typeof(Market))
        {
            if (!Market.Encode(MarketName).HasValue) Market.Add(MarketName, 852);
        }
    }

    internal static bool Supports(Symbol symbol) => symbol.ID.Market == MarketName &&
        symbol.SecurityType is SecurityType.Crypto or SecurityType.CryptoFuture &&
        symbol.Value.EndsWith("USDT", StringComparison.Ordinal) && symbol.Value.Length > 4 &&
        symbol.Value.All(char.IsAsciiLetterOrDigit) &&
        (symbol.SecurityType != SecurityType.CryptoFuture || symbol.ID.Date == SecurityIdentifier.DefaultDate);

    public string GetBrokerageSymbol(Symbol symbol)
    {
        if (!Supports(symbol)) throw new ArgumentException($"Unsupported Bitget symbol: {symbol}");
        return symbol.Value;
    }

    public Symbol GetLeanSymbol(string brokerageSymbol, SecurityType securityType, string market,
        DateTime expirationDate = default, decimal strike = 0, OptionRight optionRight = 0)
    {
        if (market != MarketName || securityType is not (SecurityType.Crypto or SecurityType.CryptoFuture) ||
            expirationDate != default || string.IsNullOrEmpty(brokerageSymbol)) throw new ArgumentException("Invalid Bitget instrument");
        var ticker = brokerageSymbol;
        var symbol = Symbol.Create(ticker, securityType, MarketName);
        if (GetBrokerageSymbol(symbol) != brokerageSymbol) throw new ArgumentException("Invalid Bitget ticker or product");
        return symbol;
    }
}

// All LEAN sizes, volumes and holdings use base units, never contract counts.
internal sealed record Instrument(Symbol Symbol, string Id, decimal Unit, decimal Tick, decimal Step, decimal Minimum, decimal MinValue = 0)
{
    internal bool Spot => Symbol.SecurityType == SecurityType.Crypto;
    internal SymbolProperties Properties => new(Id, "USDT", 1m, Tick, Step, Id, Minimum);
}
