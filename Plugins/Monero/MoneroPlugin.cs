using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;

using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Configuration;
using BTCPayServer.Hosting;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Monero.Configuration;
using BTCPayServer.Plugins.Monero.Data;
using BTCPayServer.Plugins.Monero.Payments;
using BTCPayServer.Plugins.Monero.Services;
using BTCPayServer.Plugins.Monero.Utils;
using BTCPayServer.Services;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Monero.Lws.Crypto.Derivation;

using NBitcoin;

using NBXplorer;

namespace BTCPayServer.Plugins.Monero;

public class MoneroPlugin : BaseBTCPayServerPlugin
{
    public override Version Version => new(1, 5, 0);

    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    [
        new() { Identifier = nameof(BTCPayServer), Condition = ">=2.3.7" }
    ];

    public override void Execute(IServiceCollection services)
    {
        var pluginServices = (PluginServiceCollection)services;
        var prov = pluginServices.BootstrapServices.GetRequiredService<NBXplorerNetworkProvider>();
        var chainName = prov.NetworkType;
        var backend = MoneroBackendResolver.Resolve();

        var network = new MoneroLikeSpecificBtcPayNetwork
        {
            CryptoCode = "XMR",
            DisplayName = "Monero",
            Divisibility = 12,
            DefaultRateRules =
            [
                "XMR_X = XMR_BTC * BTC_X",
                "XMR_BTC = kraken(XMR_BTC)"
            ],
            CryptoImagePath = "monero.svg",
            UriScheme = "monero"
        };
        var blockExplorerLink = chainName == ChainName.Mainnet
            ? "https://www.exploremonero.com/transaction/{0}"
            : "https://testnet.xmrchain.net/tx/{0}";
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId("XMR");
        services.AddDefaultPrettyName(pmi, network.DisplayName);
        services.AddBTCPayNetwork(network)
            .AddTransactionLinkProvider(pmi, new SimpleTransactionLinkProvider(blockExplorerLink));

        services.AddSingleton(provider => ConfigureMoneroLikeConfiguration(provider, backend));
        services.AddHttpClient("XMRclient")
            .ConfigurePrimaryHttpMessageHandler(provider =>
            {
                var configuration = provider.GetRequiredService<MoneroLikeConfiguration>();
                return !configuration.MoneroLikeConfigurationItems.TryGetValue("XMR", out var xmrConfig) ||
                       xmrConfig.Username is null || xmrConfig.Password is null
                    ? new HttpClientHandler()
                    : new HttpClientHandler
                    {
                        Credentials = new NetworkCredential(xmrConfig.Username, xmrConfig.Password),
                        PreAuthenticate = true
                    };
            });

        switch (backend)
        {
            case MoneroBackend.LwsServer:
                services.AddSingleton<ISubaddressDeriver, MoneroSubaddressDeriver>();
                services.AddSingleton<IMoneroLwsProvider, MoneroLwsProvider>();
                services.AddSingleton<IMoneroStoreBackend, LwsStoreBackend>();
                services.AddSingleton<IMoneroSummaryProvider>(p => p.GetRequiredService<IMoneroLwsProvider>());
                services.AddSingleton<IMoneroInvoiceBackend, LwsInvoiceBackend>();
                services.AddHostedService<MoneroSummaryLwsUpdater>();
                services.AddHostedService<MoneroLwsLoadUpService>();
                services.AddHostedService<MoneroLwsPaymentListener>();
                services.AddHostedService<MoneroLwsZmqListener>();
                break;
            case MoneroBackend.WalletRpc:
                services.AddSingleton<IMoneroRpcProvider, MoneroRpcProvider>();
                services.AddSingleton<IMoneroStoreBackend, WalletRpcStoreBackend>();
                services.AddSingleton<IMoneroInvoiceBackend, WalletRpcInvoiceBackend>();
                services.AddSingleton<IMoneroSummaryProvider>(p => p.GetRequiredService<IMoneroRpcProvider>());
                services.AddHostedService<MoneroSummaryRpcUpdater>();
                services.AddHostedService<MoneroRpcLoadUpService>();
                services.AddHostedService<MoneroRpcListener>();
                break;
            default:
                throw new InvalidOperationException($"Unsupported Monero backend: {MoneroBackendResolver.Resolve()}");
        }

        services.AddSingleton(provider =>
            (IPaymentMethodHandler)ActivatorUtilities.CreateInstance(provider, typeof(MoneroLikePaymentMethodHandler),
                network));
        services.AddSingleton(provider =>
            (IPaymentLinkExtension)ActivatorUtilities.CreateInstance(provider, typeof(MoneroPaymentLinkExtension),
                network, pmi));
        services.AddSingleton(provider =>
            (ICheckoutModelExtension)ActivatorUtilities.CreateInstance(provider, typeof(MoneroCheckoutModelExtension),
                network, pmi));

        services.AddUIExtension("store-wallets-nav", "/Views/Monero/StoreWalletsNavMoneroExtension.cshtml");
        services.AddUIExtension("store-invoices-payments", "/Views/Monero/ViewMoneroLikePaymentData.cshtml");
        services.AddSingleton<ISyncSummaryProvider, MoneroSyncSummaryProvider>();
        services.AddPluginDbContext<MoneroDbContext>();
    }

    class SimpleTransactionLinkProvider(string blockExplorerLink) : DefaultTransactionLinkProvider(blockExplorerLink)
    {
        public override string GetTransactionLink(string paymentId)
        {
            return string.IsNullOrEmpty(BlockExplorerLink)
                ? null
                : string.Format(CultureInfo.InvariantCulture, BlockExplorerLink, paymentId);
        }
    }

    private static MoneroLikeConfiguration ConfigureMoneroLikeConfiguration(
        IServiceProvider serviceProvider, MoneroBackend backend)
    {
        var configuration = serviceProvider.GetService<IConfiguration>();
        var btcPayNetworkProvider = serviceProvider.GetService<BTCPayNetworkProvider>();
        var logger = serviceProvider.GetRequiredService<ILogger<MoneroPlugin>>();
        var result = new MoneroLikeConfiguration();

        var supportedNetworks = btcPayNetworkProvider.GetAll()
            .OfType<MoneroLikeSpecificBtcPayNetwork>();

        foreach (var moneroLikeSpecificBtcPayNetwork in supportedNetworks)
        {
            var daemonUri =
                configuration.GetOrDefault<Uri>($"{moneroLikeSpecificBtcPayNetwork.CryptoCode}_daemon_uri",
                    null);
            var walletDaemonUri =
                configuration.GetOrDefault<Uri>(
                    $"{moneroLikeSpecificBtcPayNetwork.CryptoCode}_wallet_daemon_uri", null);
            var walletDaemonWalletDirectory =
                configuration.GetOrDefault<string>(
                    $"{moneroLikeSpecificBtcPayNetwork.CryptoCode}_wallet_daemon_walletdir", null);
            var daemonUsername =
                configuration.GetOrDefault<string>(
                    $"{moneroLikeSpecificBtcPayNetwork.CryptoCode}_daemon_username", null);
            var daemonPassword =
                configuration.GetOrDefault<string>(
                    $"{moneroLikeSpecificBtcPayNetwork.CryptoCode}_daemon_password", null);
            var lwsUri =
                configuration.GetOrDefault<Uri>(
                    $"{moneroLikeSpecificBtcPayNetwork.CryptoCode}_lws_uri", null);
            var lwsZmqUri =
                configuration.GetOrDefault<Uri>(
                    $"{moneroLikeSpecificBtcPayNetwork.CryptoCode}_lws_zmq_uri", null);
            var lwsAdminUri =
                configuration.GetOrDefault<Uri>(
                    $"{moneroLikeSpecificBtcPayNetwork.CryptoCode}_lws_admin_uri", null);
            var lwsAdminKey =
                configuration.GetOrDefault<string>(
                    $"{moneroLikeSpecificBtcPayNetwork.CryptoCode}_lws_admin_key", null);
            var lwsAdminKeyFile =
                configuration.GetOrDefault<string>(
                    $"{moneroLikeSpecificBtcPayNetwork.CryptoCode}_lws_admin_key_file", null);
            var lwsUsername =
                configuration.GetOrDefault<string>(
                    $"{moneroLikeSpecificBtcPayNetwork.CryptoCode}_lws_username", null);
            var lwsPassword =
                configuration.GetOrDefault<string>(
                    $"{moneroLikeSpecificBtcPayNetwork.CryptoCode}_lws_password", null);

            var isLwsBackend = backend == MoneroBackend.LwsServer;
            if (isLwsBackend && string.IsNullOrEmpty(lwsAdminKey) && File.Exists(lwsAdminKeyFile))
            {
                try
                {
                    lwsAdminKey = File.ReadAllText(lwsAdminKeyFile).Trim();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "BTCPAY_{CryptoCode}_LWS_ADMIN_KEY_FILE could not be read",
                            moneroLikeSpecificBtcPayNetwork.CryptoCode.ToUpperInvariant());
                    lwsAdminKey = null;
                }
            }

            if (isLwsBackend
                    ? lwsUri is null || lwsZmqUri is null || lwsAdminUri is null || lwsAdminKey is null
                    : daemonUri is null || walletDaemonUri is null)
            {

                var cryptoCode = moneroLikeSpecificBtcPayNetwork.CryptoCode.ToUpperInvariant();

                if (isLwsBackend)
                {
                    if (lwsUri is null)
                    {
                        logger.LogWarning("BTCPAY_{CryptoCode}_LWS_URI is not configured", cryptoCode);
                    }

                    if (lwsZmqUri is null)
                    {
                        logger.LogWarning("BTCPAY_{CryptoCode}_LWS_ZMQ_URI is not configured", cryptoCode);
                    }

                    if (lwsAdminUri is null)
                    {
                        logger.LogWarning("BTCPAY_{CryptoCode}_LWS_ADMIN_URI is not configured", cryptoCode);
                    }

                    if (lwsAdminKey is null)
                    {
                        logger.LogWarning(
                            "Neither BTCPAY_{CryptoCode}_LWS_ADMIN_KEY nor a readable BTCPAY_{CryptoCode}_LWS_ADMIN_KEY_FILE is configured",
                            cryptoCode, cryptoCode);
                    }

                    if (lwsUsername is null)
                    {
                        logger.LogWarning("BTCPAY_{CryptoCode}_LWS_USERNAME is not configured", cryptoCode);
                    }

                    if (lwsPassword is null)
                    {
                        logger.LogWarning("BTCPAY_{CryptoCode}_LWS_PASSWORD is not configured", cryptoCode);
                    }
                }
                else
                {
                    if (daemonUri is null)
                    {
                        logger.LogWarning("BTCPAY_{CryptoCode}_DAEMON_URI is not configured", cryptoCode);
                    }

                    if (walletDaemonUri is null)
                    {
                        logger.LogWarning("BTCPAY_{CryptoCode}_WALLET_DAEMON_URI is not configured", cryptoCode);
                    }
                }

                logger.LogWarning("{CryptoCode} got disabled as it is not fully configured.", cryptoCode);
            }
            else
            {
                result.MoneroLikeConfigurationItems.Add(moneroLikeSpecificBtcPayNetwork.CryptoCode,
                    new MoneroLikeConfigurationItem
                    {
                        DaemonRpcUri = daemonUri,
                        Username = daemonUsername,
                        Password = daemonPassword,
                        InternalWalletRpcUri = walletDaemonUri,
                        WalletDirectory = walletDaemonWalletDirectory,
                        LwsUri = lwsUri,
                        LwsZmqUri = lwsZmqUri,
                        LwsAdminUri = lwsAdminUri,
                        LwsAdminKey = lwsAdminKey,
                        LwsUsername = lwsUsername,
                        LwsPassword = lwsPassword
                    });
            }
        }

        return result;
    }
}