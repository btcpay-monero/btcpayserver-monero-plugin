using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Plugins.Monero.Configuration;
using BTCPayServer.Plugins.Monero.Utils;

using Microsoft.Extensions.Logging;

using Monero.Common;
using Monero.Daemon.Common;
using Monero.Lws;
using Monero.Lws.Common;
using Monero.Lws.Response;

namespace BTCPayServer.Plugins.Monero.Services;

public interface IMoneroLwsProvider : IMoneroSummaryProvider
{
    Task<MoneroLwsLoginResponse> Login(string address, string viewKey);
    Task AddPaymentWebhook(string primaryAddress, CancellationToken ct);
    Task<MoneroLwsImportWalletResponse> ImportWalletRequest(string address, string viewKey, long fromHeight);
    Task<MoneroSummary> UpdateSummary(string cryptoCode, string address = null, string viewKey = null);
    ImmutableDictionary<string, MoneroRpcConnection> DaemonRpcClients { get; }
    Task UpsertSubaddress(string address, string viewKey, uint major, uint minorFrom, uint minorTo);
    Task<MoneroLwsGetAddressTxsResponse> GetAddressTxs(string address, string viewKey);
    Task<MoneroLwsGetSubaddrsResponse> GetSubaddrs(string address, string viewKey);
}

public class MoneroLwsProvider : IMoneroLwsProvider
{
    private readonly MoneroLwsService _lws;
    private readonly ILogger<MoneroLwsProvider> _logger;
    private readonly EventAggregator _eventAggregator;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly MoneroLikeConfigurationItem _item;
    public ImmutableDictionary<string, MoneroRpcConnection> DaemonRpcClients { get; }
    public ConcurrentDictionary<string, MoneroSummary> Summaries { get; } = new();

    public MoneroLwsProvider(MoneroLikeConfiguration moneroLikeConfiguration, ILogger<MoneroLwsProvider> logger,
        EventAggregator eventAggregator,
        IHttpClientFactory httpClientFactory)
    {
        _logger = logger;
        _eventAggregator = eventAggregator;
        _httpClientFactory = httpClientFactory;

        if (!moneroLikeConfiguration.MoneroLikeConfigurationItems.TryGetValue("XMR", out var item))
        {
            throw new InvalidOperationException(
                "XMR is not configured due to incomplete configuration (e.g. BTCPAY_XMR_LWS_ZMQ_URI)");
        }
        _item = item;

        if (item.LwsUri is null)
        {
            throw new InvalidOperationException("BTCPAY_XMR_LWS_URI is not configured");
        }

        DaemonRpcClients =
            moneroLikeConfiguration.MoneroLikeConfigurationItems.ToImmutableDictionary(pair => pair.Key,
                pair => new MoneroRpcConnection(pair.Value.DaemonRpcUri, pair.Value.Username, pair.Value.Password,
                    httpClientFactory.CreateClient($"{pair.Key}client")));

        _lws = new MoneroLwsService(item.LwsUri, "", "", item.LwsUsername ?? "", item.LwsPassword ?? "");
    }

    public async Task UpsertSubaddress(string address, string viewKey, uint major, uint minorFrom, uint minorTo)
    {
        var entry = new MoneroLwsSubaddrsEntry
        {
            AccountIndex = major,
            Ranges = [[minorFrom, minorTo]]
        };

        await _lws.UpsertSubaddrs(address, viewKey, [entry], getAll: false);
    }

    public Task<MoneroLwsGetAddressTxsResponse> GetAddressTxs(string address, string viewKey)
    {
        return _lws.GetAddressTxs(address, viewKey);
    }

    public Task<MoneroLwsGetSubaddrsResponse> GetSubaddrs(string address, string viewKey)
    {
        return _lws.GetSubaddrs(address, viewKey);
    }

    public async Task AddPaymentWebhook(string primaryAddress, CancellationToken ct = default)
    {
        if (_item.LwsAdminUri is null)
        {
            _logger.LogWarning("LWS admin URI not configured, payment webhook not registered");
            return;
        }

        var sanitizedAddress = LogSanitizer.Sanitize(primaryAddress);

        try
        {
            var http = _httpClientFactory.CreateClient("XMR-lws-admin");

            await PostAdmin(http, "webhook_delete",
                new { @params = new { addresses = new[] { primaryAddress } } }, sanitizedAddress, ct);

            await PostAdmin(http, "webhook_add",
                new
                {
                    @params = new
                    {
                        type = "tx-confirmation",
                        url = "zmq",
                        address = primaryAddress,
                        token = "btcpay-xmr",
                        confirmations = 0
                    }
                }, sanitizedAddress, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to register LWS payment webhook for {Address}", sanitizedAddress);
        }
    }

    private async Task PostAdmin(HttpClient http, string method, object body, string sanitizedAddress,
        CancellationToken ct)
    {
        var endpoint = new Uri(_item.LwsAdminUri, method);
        using var resp = await http.PostAsJsonAsync(endpoint, body, ct);
        var text = LogSanitizer.Sanitize(await resp.Content.ReadAsStringAsync(ct));

        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogError("{Method} failed for {Address}: {Status} {Body}",
                method, sanitizedAddress, (int)resp.StatusCode, text);
            return;
        }

        _logger.LogInformation("{Method} succeeded for {Address}: {Response}", method, sanitizedAddress, text);
    }

    public bool IsAvailable(string cryptoCode)
    {
        cryptoCode = cryptoCode.ToUpperInvariant();
        return Summaries.ContainsKey(cryptoCode) && IsAvailable(Summaries[cryptoCode]);
    }

    private static bool IsAvailable(MoneroSummary summary)
    {
        return summary.Synced &&
               summary.LwsAvailable;
    }

    public async Task<MoneroSummary> UpdateSummary(string cryptoCode, string address, string viewKey)
    {
        if (!DaemonRpcClients.TryGetValue(cryptoCode.ToUpperInvariant(), out var daemonRpcClient))
        {
            return null;
        }

        var summary = new MoneroSummary();
        try
        {
            var daemonResult =
                await daemonRpcClient.SendCommandAsync<NoRequestModel, MoneroDaemonInfo>("get_info",
                    NoRequestModel.Instance);
            summary.TargetHeight = daemonResult.TargetHeight.GetValueOrDefault(0);
            summary.CurrentHeight = daemonResult.Height;
            summary.DaemonVersion = daemonResult.Version;
            summary.Restricted = daemonResult.IsRestricted;
            summary.TargetHeight = summary.TargetHeight == 0 ? summary.CurrentHeight : summary.TargetHeight;
            summary.Synced = !daemonResult.BusySyncing;
            summary.UpdatedAt = DateTime.UtcNow;
            summary.DaemonAvailable = true;
        }
        catch
        {
            summary.DaemonAvailable = false;
        }

        try
        {
            var lwsVersion = await _lws.GetVersion();
            summary.LwsVersion = lwsVersion.ServerVersion;
            summary.LwsAvailable = true;
        }
        catch
        {
            summary.LwsAvailable = false;
        }

        if (!string.IsNullOrEmpty(address) && !string.IsNullOrEmpty(viewKey))
        {
            try
            {
                var addressInfo = await _lws.GetAddressInfo(address, viewKey);
                summary.WalletHeight = checked((ulong)addressInfo.ScannedHeight);
                summary.WalletAvailable = true;
            }
            catch
            {
                summary.WalletAvailable = false;
            }
        }

        var changed = !Summaries.ContainsKey(cryptoCode) || IsAvailable(cryptoCode) != IsAvailable(summary);

        Summaries[cryptoCode] = summary;
        if (changed)
        {
            _eventAggregator.Publish(
                new MoneroDaemonStateChange { Summary = summary, CryptoCode = cryptoCode });
        }

        return summary;
    }

    public async Task<MoneroLwsLoginResponse> Login(string address, string viewKey)
    {
        var response = await _lws.Login(address, viewKey, createAccount: true, generatedLocally: false);
        _logger.LogInformation("Successful LWS login for {Address}: newAccount={New}, startHeight={Height}",
            LogSanitizer.Sanitize(address), response.NewAddress, response.StartHeight);

        await AddPaymentWebhook(address);

        return response;
    }

    public async Task<MoneroLwsImportWalletResponse> ImportWalletRequest(string address, string viewKey,
        long fromHeight)
    {
        var response = await _lws.ImportWallet(address, viewKey, fromHeight);
        _logger.LogInformation("Successful LWS import for {Address} from height {Height}: newRequest={New}",
            LogSanitizer.Sanitize(address), fromHeight, response.NewRequest);
        return response;
    }
}