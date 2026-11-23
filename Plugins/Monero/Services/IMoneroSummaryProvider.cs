using System.Collections.Concurrent;

namespace BTCPayServer.Plugins.Monero.Services;

public interface IMoneroSummaryProvider
{
    ConcurrentDictionary<string, MoneroSummary> Summaries { get; }
    bool IsAvailable(string cryptoCode);
}