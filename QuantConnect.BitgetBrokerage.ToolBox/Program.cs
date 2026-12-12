using QuantConnect.Brokerages.Bitget.ToolBox;
using System.Globalization;
using QuantConnect;
using QuantConnect.Brokerages.Bitget;
using QuantConnect.Data;

QuantConnect.Logging.Log.LogHandler = new QuantConnect.Logging.ConsoleErrorLogHandler();
if (args.Length != 5 || !Enum.TryParse<SecurityType>(args[0], out var type) ||
    !Enum.TryParse<Resolution>(args[2], out var resolution) || resolution is not (Resolution.Minute or Resolution.Hour or Resolution.Daily))
{
    Console.Error.WriteLine("Usage: Crypto|CryptoFuture EXCHANGE_SYMBOL Minute|Hour|Daily START_UTC END_UTC");
    return 2;
}
DateTime Parse(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime;
var symbol = new BitgetSymbolMapper().GetLeanSymbol(args[1], type, "bitget");
var request = new DataDownloaderGetParameters(symbol, resolution, Parse(args[3]), Parse(args[4]), TickType.Trade);
using var downloader = new BitgetBrokerageDownloader();
foreach (QuantConnect.Data.Market.TradeBar bar in downloader.Get(request))
    Console.WriteLine(FormattableString.Invariant($"{bar.Time:yyyy-MM-ddTHH:mm:ssZ},{bar.Open},{bar.High},{bar.Low},{bar.Close},{bar.Volume}"));
return 0;

namespace QuantConnect.Brokerages.Bitget.ToolBox
{
    public sealed class BitgetBrokerageDownloader : IDataDownloader, IDisposable
    {
        private readonly BitgetBrokerage _brokerage = new();
        public IEnumerable<BaseData> Get(DataDownloaderGetParameters p) => p.TickType == TickType.Trade
            ? _brokerage.GetBars(p.Symbol, p.Resolution, p.StartUtc, p.EndUtc) : Enumerable.Empty<BaseData>();
        public void Dispose() => _brokerage.Dispose();
    }
}
