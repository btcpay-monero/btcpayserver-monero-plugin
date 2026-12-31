using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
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
    Task<MoneroLwsImportWalletResponse> ImportWalletRequest(string address, string viewKey, long fromHeight);
    Task<MoneroSummary> UpdateSummary(string cryptoCode, string address, string viewKey);
    ImmutableDictionary<string, MoneroRpcConnection> DaemonRpcClients { get; }
    Task UpsertSubaddress(string address, string viewKey, uint major, uint minorFrom, uint minorTo);
    Task<MoneroLwsGetAddressTxsResponse> GetAddressTxs(string address, string viewKey);
    Task<MoneroLwsGetSubaddrsResponse> GetSubaddrs(string address, string viewKey);
    Task EnsurePaymentWebhook(string primaryAddress, CancellationToken ct);
    Task Rescan(string walletPrimaryAddress, long height, CancellationToken ct);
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

    public async Task EnsurePaymentWebhook(string primaryAddress, CancellationToken ct)
    {
        if (_item.LwsAdminUri is null)
        {
            return;
        }

        // Per-address token, so we can recognize our webhook in webhook_list
        var token = $"btcpay-xmr:{primaryAddress}";

        using var list = await PostAdmin("webhook_list", new { }, ct);
        var exists = list.RootElement.TryGetProperty("webhooks", out var hooks) &&
                     hooks.EnumerateArray()
                         .SelectMany(h => h.GetProperty("value").EnumerateArray())
                         .Any(v => v.GetProperty("token").GetString() == token);
        if (exists)
        {
            return;
        }

        using var added = await PostAdmin("webhook_add", new
        {
            type = "tx-confirmation",
            url = "zmq",
            address = primaryAddress,
            token,
            confirmations = 0
        }, ct);
        _logger.LogInformation("Registered LWS payment webhook for {Address}",
            LogSanitizer.Sanitize(primaryAddress));
    }

    public async Task Rescan(string walletPrimaryAddress, long height, CancellationToken ct)
    {
        if (_item.LwsAdminUri is null)
        {
            throw new InvalidOperationException("LWS admin URI is not configured, cannot rescan");
        }

        using var response = await PostAdmin("rescan", new
        {
            height,
            addresses = new[] { walletPrimaryAddress }
        }, ct);

        _logger.LogInformation("Requested LWS rescan of {Address} from height {Height}",
            LogSanitizer.Sanitize(walletPrimaryAddress), height);
    }

    private async Task<JsonDocument> PostAdmin(string method, object parameters, CancellationToken ct)
    {
        var body = new Dictionary<string, object>
        {
            ["params"] = parameters,
            ["auth"] = !string.IsNullOrEmpty(_item.LwsAdminKey)
                ? _item.LwsAdminKey
                : (await File.ReadAllTextAsync(_item.LwsAdminKeyFile, ct)).Trim()
        };

        var http = _httpClientFactory.CreateClient("XMR-lws-admin");
        using var resp = await http.PostAsJsonAsync(new Uri(_item.LwsAdminUri, method), body, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        return !resp.IsSuccessStatusCode
            ? throw new HttpRequestException(
                $"{method} failed: {(int)resp.StatusCode} {LogSanitizer.Sanitize(text)}")
            : JsonDocument.Parse(text);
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

        try
        {
            await EnsurePaymentWebhook(address, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Webhook registration failed, the updater will retry");
        }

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