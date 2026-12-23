using System.Collections.Generic;
using System.Linq;

using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client.Models;
using BTCPayServer.Payments;

namespace BTCPayServer.Plugins.Monero.Services;

public class MoneroSyncSummaryProvider : ISyncSummaryProvider
{
    private readonly IMoneroSummaryProvider _moneroSummaryProvider;

    public MoneroSyncSummaryProvider(IMoneroSummaryProvider moneroSummaryProvider)
    {
        _moneroSummaryProvider = moneroSummaryProvider;
    }

    public bool AllAvailable()
    {
        return _moneroSummaryProvider.Summaries.All(pair => pair.Value.DaemonAvailable);
    }

    public string Partial => "/Views/Monero/MoneroSyncSummary.cshtml";

    public IEnumerable<ISyncStatus> GetStatuses()
    {
        return _moneroSummaryProvider.Summaries.Select(pair => new MoneroSyncStatus
        {
            Summary = pair.Value,
            PaymentMethodId = PaymentMethodId.Parse(pair.Key).ToString()
        });
    }
}

public class MoneroSyncStatus : SyncStatus, ISyncStatus
{
    public override bool Available
    {
        get
        {
            return Summary?.WalletAvailable ?? false;
        }
    }

    public MoneroSummary Summary { get; set; }
}