using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Plugins.Monero.Configuration;
using BTCPayServer.Plugins.Monero.Payments;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Monero.Common;

using NetMQ;
using NetMQ.Sockets;

namespace BTCPayServer.Plugins.Monero.Services;

public sealed class MoneroLwsZmqListener(
    MoneroLikeConfiguration config,
    EventAggregator events,
    ILogger<MoneroLwsZmqListener> logger) : BackgroundService
{
    private static readonly string[] Topics =
    [
        "json-full-payment_hook",
        "json-full-spend_hook",
        "json-minimal-scanned"
    ];

    private readonly Dictionary<string, long> _lastIndex = [];

    protected override Task ExecuteAsync(CancellationToken ct) =>
        Task.Factory.StartNew(() => Run(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void Run(CancellationToken ct)
    {
        if (!config.MoneroLikeConfigurationItems.TryGetValue("XMR", out var cfg) || cfg.LwsZmqUri is null)
        {
            logger.LogWarning("BTCPAY_XMR_LWS_ZMQ_URI not configured, LWS ZMQ listener disabled");
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var sub = new SubscriberSocket();
                sub.Options.ReconnectInterval = TimeSpan.FromSeconds(1);
                sub.Connect(cfg.LwsZmqUri.ToString().TrimEnd('/')); // tcp://lws:5556
                foreach (var t in Topics)
                {
                    sub.Subscribe(t);
                }

                // PUB/SUB drops messages while disconnected -> force a full resync
                events.Publish(new MoneroEvent { CryptoCode = "XMR", BlockHash = "resync" });

                while (!ct.IsCancellationRequested)
                {
                    if (!sub.TryReceiveFrameString(TimeSpan.FromSeconds(1), out var msg))
                    {
                        continue;
                    }

                    Handle(msg);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "LWS ZMQ listener failed, retrying");
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
            }
        }
    }

    private void Handle(string msg)
    {
        // assumed framing "<topic>:<json>", same as monerod's ZMQ pub
        var sep = msg.IndexOf(':');
        if (sep < 0)
        {
            return;
        }

        var topic = msg[..sep];

        using var doc = JsonDocument.Parse(msg.AsMemory(sep + 1));
        var root = doc.RootElement;
        var index = root.GetProperty("index").GetInt64();
        var ev = root.GetProperty("event");

        // gaps in per-topic index => dropped events => resync
        if (_lastIndex.TryGetValue(topic, out var last) && index != last + 1)
        {
            logger.LogWarning("Gap on {Topic}: {Last} -> {Index}", topic, last, index);
            events.Publish(new MoneroEvent { CryptoCode = "XMR", BlockHash = "resync" });
        }

        _lastIndex[topic] = index;

        switch (topic)
        {
            case "json-full-payment_hook":
                var tx = ev.GetProperty("tx_info");
                if (!tx.TryGetProperty("recipient", out var rec))
                {
                    logger.LogWarning("payment_hook without recipient: {Msg}", msg);
                    break;
                }

                var pay = new MoneroLwsPaymentEvent
                {
                    TransactionHash = tx.GetProperty("tx_hash").GetString(),
                    OutputIndex = tx.GetProperty("index").GetUInt32(),
                    Amount = tx.GetProperty("amount").GetInt64(),
                    SubaccountIndex = rec.GetProperty("maj_i").GetUInt32(),
                    SubaddressIndex = rec.GetProperty("min_i").GetUInt32(),
                    Confirmations = ev.GetProperty("confirmations").GetInt32(),
                    BlockHeight = tx.TryGetProperty("block", out var b) ? b.GetUInt64() : 0,
                };
                logger.LogDebug("payment_hook {Event}", pay);
                events.Publish(pay);
                break;

            case "json-minimal-scanned": // replaces block-notify
                events.Publish(new MoneroEvent { CryptoCode = "XMR", BlockHash = ev.GetProperty("id").GetString(), });
                break;
        }
    }
}