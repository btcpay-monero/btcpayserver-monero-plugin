using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.HostedServices;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Monero.Data;
using BTCPayServer.Plugins.Monero.Services;
using BTCPayServer.Plugins.Monero.Utils;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Monero.Common;
using Monero.Lws.Crypto.Derivation;

using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Monero.Payments;

public class MoneroLwsPaymentListener : EventHostedServiceBase
{
    private const string CryptoCode = "XMR";

    private readonly InvoiceRepository _invoiceRepository;
    private readonly EventAggregator _eventAggregator;
    private readonly IMoneroLwsProvider _lws;
    private readonly BTCPayNetworkProvider _networkProvider;
    private readonly ILogger<MoneroLwsPaymentListener> _logger;
    private readonly PaymentMethodHandlerDictionary _handlers;
    private readonly InvoiceActivator _invoiceActivator;
    private readonly PaymentService _paymentService;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISubaddressDeriver _deriver;
    private readonly PaymentMethodId _pmi = PaymentTypes.CHAIN.GetPaymentMethodId(CryptoCode);

    public MoneroLwsPaymentListener(
        EventAggregator eventAggregator,
        ILogger<MoneroLwsPaymentListener> logger,
        InvoiceRepository invoiceRepository,
        IMoneroLwsProvider lws,
        BTCPayNetworkProvider networkProvider,
        PaymentMethodHandlerDictionary handlers,
        InvoiceActivator invoiceActivator,
        PaymentService paymentService,
        IServiceScopeFactory scopeFactory,
        ISubaddressDeriver deriver) : base(eventAggregator, logger)
    {
        _eventAggregator = eventAggregator;
        _logger = logger;
        _invoiceRepository = invoiceRepository;
        _lws = lws;
        _networkProvider = networkProvider;
        _handlers = handlers;
        _invoiceActivator = invoiceActivator;
        _paymentService = paymentService;
        _scopeFactory = scopeFactory;
        _deriver = deriver;
    }

    protected override void SubscribeToEvents()
    {
        base.SubscribeToEvents();
        Subscribe<MoneroLwsPaymentEvent>();
        Subscribe<MoneroEvent>();
        Subscribe<MoneroDaemonStateChange>();
    }

    protected override async Task ProcessEvent(object evt, CancellationToken ct)
    {
        switch (evt)
        {
            case MoneroDaemonStateChange s when _lws.IsAvailable(s.CryptoCode):
                _logger.LogInformation("{Code} just became available", s.CryptoCode);
                await RefreshPendingPayments(ct);
                break;

            case MoneroEvent e when _lws.IsAvailable(e.CryptoCode) && !string.IsNullOrEmpty(e.BlockHash):
                await RefreshPendingPayments(ct);
                _eventAggregator.Publish(new NewBlockEvent { PaymentMethodId = _pmi });
                break;

            case MoneroLwsPaymentEvent p when _lws.IsAvailable(p.CryptoCode):
                await OnPaymentHook(p);
                break;

            default:
                _logger.LogDebug("Ignoring unhandled event: {Event}", evt);
                break;
        }
    }

    private async Task<MoneroStoreWallet> LoadWallet(CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MoneroDbContext>();
        return await db.StoreWallets.AsNoTracking()
            .SingleOrDefaultAsync(w => w.StoreId == MoneroStoreWallet.DefaultKey, ct);
    }

    private async Task<InvoiceEntity[]> GetActiveInvoices()
    {
        var invoices = await _invoiceRepository.GetMonitoredInvoices(_pmi);
        return invoices.Where(i => i.GetPaymentPrompt(_pmi)?.Activated is true).ToArray();
    }

    private async Task OnPaymentHook(MoneroLwsPaymentEvent p)
    {
        var handler = (MoneroLikePaymentMethodHandler)_handlers[_pmi];
        var paymentsToUpdate = new List<(PaymentEntity Payment, InvoiceEntity invoice)>();

        foreach (var invoice in await GetActiveInvoices())
        {
            var d = handler.ParsePaymentPromptDetails(invoice.GetPaymentPrompt(_pmi)?.Details);

            // every subaddress this invoice has used: the current one plus those of earlier (partial) payments
            var used = GetMoneroPayments(invoice)
                .Select(x => handler.ParsePaymentDetails(x.Details))
                .Select(x => ((uint)x.SubaccountIndex, (uint)x.SubaddressIndex))
                .Append(((uint)d.AccountIndex, d.AddressIndex))
                .ToHashSet();

            if (!used.Contains((p.SubaccountIndex, p.SubaddressIndex)))
            {
                continue;
            }

            await HandlePaymentData(p.Amount, p.SubaccountIndex, p.SubaddressIndex,
                p.TransactionHash, p.Confirmations, p.BlockHeight, 0, invoice, paymentsToUpdate, p.OutputIndex);
            break;
        }

        await FlushUpdates(paymentsToUpdate);
    }

    // ---- confirmation refresh -----------------------------------------------------

    private async Task RefreshPendingPayments(CancellationToken ct)
    {
        var wallet = await LoadWallet(ct);
        if (wallet is null)
        {
            return;
        }

        var invoices = await GetActiveInvoices();
        if (invoices.Length == 0)
        {
            return;
        }

        var txs = await _lws.GetAddressTxs(wallet.PrimaryAddress, wallet.PrivateViewKey);
        var byHash = txs.Transactions.GroupBy(t => t.Hash).ToDictionary(g => g.Key, g => g.First());

        var handler = (MoneroLikePaymentMethodHandler)_handlers[_pmi];
        var paymentsToUpdate = new List<(PaymentEntity Payment, InvoiceEntity invoice)>();

        foreach (var invoice in invoices)
        {
            foreach (var payment in GetMoneroPayments(invoice))
            {
                var data = handler.ParsePaymentDetails(payment.Details);
                if (!byHash.TryGetValue(data.TransactionId, out var tx))
                {
                    continue; // not (yet) visible to LWS; keep current state
                }

                var confirmations = tx.Mempool || tx.Height is null
                    ? 0
                    : (int)Math.Max(0, txs.BlockchainHeight - tx.Height.Value + 1);

                if (confirmations == data.ConfirmationCount)
                {
                    continue;
                }

                data.ConfirmationCount = confirmations;
                data.BlockHeight = (ulong)(tx.Height ?? 0);
                payment.Status = GetStatus(data, invoice.SpeedPolicy)
                    ? PaymentStatus.Settled
                    : PaymentStatus.Processing;
                payment.Details = JToken.FromObject(data, handler.Serializer);
                paymentsToUpdate.Add((payment, invoice));
            }
        }

        await FlushUpdates(paymentsToUpdate);
    }

    private async Task FlushUpdates(List<(PaymentEntity Payment, InvoiceEntity invoice)> paymentsToUpdate)
    {
        if (paymentsToUpdate.Count == 0)
        {
            return;
        }

        await _paymentService.UpdatePayments(paymentsToUpdate.Select(t => t.Payment).ToList());
        foreach (var g in paymentsToUpdate.GroupBy(t => t.invoice.Id))
        {
            _eventAggregator.Publish(new InvoiceNeedUpdateEvent(g.Key));
        }
    }

    // ---- shared with MoneroRpcListener (extract later) ----------------------------

    private IEnumerable<PaymentEntity> GetMoneroPayments(InvoiceEntity invoice) =>
        invoice.GetPayments(false).Where(p => p.PaymentMethodId == _pmi);

    private async Task HandlePaymentData(long totalAmount, uint subaccountIndex,
    uint subaddressIndex, string txId, int confirmations, ulong blockHeight, int locktime,
    InvoiceEntity invoice, List<(PaymentEntity Payment, InvoiceEntity invoice)> paymentsToUpdate,
    uint? outputIndex = null)
    {
        var network = _networkProvider.GetNetwork(CryptoCode);
        var handler = (MoneroLikePaymentMethodHandler)_handlers[_pmi];
        var prompt = invoice.GetPaymentPrompt(_pmi);
        if (prompt?.Details is null)
        {
            _logger.LogWarning("No activated {PaymentMethodId} prompt on invoice {InvoiceId}, skipping tx {TxId}",
                _pmi, invoice.Id, txId);
            return;
        }

        var promptDetails = handler.ParsePaymentPromptDetails(prompt.Details);
        var id = $"{txId}#{subaccountIndex}#{subaddressIndex}";

        // pin the prompt to the address that actually received the payment (see RPC PR #109)
        var wallet = await LoadWallet(CancellationToken);
        if (wallet is null)
        {
            return;
        }

        var address = _deriver.Derive(wallet.PrimaryAddress, wallet.PrivateViewKey,
            subaccountIndex, subaddressIndex);

        if (prompt.Destination != address)
        {
            prompt.Destination = address;
            await _invoiceRepository.UpdatePrompt(invoice.Id, prompt, [address]);
            invoice = await _invoiceRepository.GetInvoice(invoice.Id);
        }

        var existing = GetMoneroPayments(invoice).SingleOrDefault(c => c.Id == id);
        var prev = existing is null ? null : handler.ParsePaymentDetails(existing.Details);

        var details = new MoneroLikePaymentData
        {
            SubaccountIndex = subaccountIndex,
            SubaddressIndex = subaddressIndex,
            TransactionId = txId,
            ConfirmationCount = confirmations,
            BlockHeight = blockHeight,
            LockTime = locktime,
            InvoiceSettledConfirmationThreshold = promptDetails.InvoiceSettledConfirmationThreshold
        };

        decimal amount;
        if (existing is not null && prev!.OutputAmounts is null)
        {
            // Legacy RPC-created row: its amount is already the full tx total, keep it.
            amount = existing.Value;
        }
        else if (outputIndex is not null)
        {
            // LWS hook: accumulate per output. Replays (conf=0 -> conf=1) overwrite the same key.
            var map = prev?.OutputAmounts is { } m ? new Dictionary<uint, long>(m) : [];
            map[outputIndex.Value] = totalAmount;
            details.OutputAmounts = map;
            amount = MoneroMoney.Convert(map.Values.Sum());
        }
        else
        {
            // RPC-style call (aggregated amount)
            amount = MoneroMoney.Convert(totalAmount);
        }

        var status = GetStatus(details, invoice.SpeedPolicy) ? PaymentStatus.Settled : PaymentStatus.Processing;

        if (existing is null)
        {
            var paymentData = new PaymentData
            {
                Status = status,
                Amount = amount,
                Created = DateTimeOffset.UtcNow,
                Id = id,
                Currency = network?.CryptoCode,
                InvoiceDataId = invoice.Id,
            }.Set(invoice, handler, details);

            var payment = await _paymentService.AddPayment(paymentData, [txId]);
            if (payment != null)
            {
                await ReceivedPayment(invoice, payment);
            }
        }
        else
        {
            existing.Status = status;
            existing.Value = amount;
            existing.Details = JToken.FromObject(details, handler.Serializer);
            paymentsToUpdate.Add((existing, invoice));
        }
    }

    private async Task ReceivedPayment(InvoiceEntity invoice, PaymentEntity payment)
    {
        _logger.LogInformation("Invoice {Id} received payment {Value} {Currency} {PaymentId}",
            invoice.Id, payment.Value, payment.Currency, payment.Id);

        var prompt = invoice.GetPaymentPrompt(payment.PaymentMethodId);
        if (prompt != null && prompt.Activated && prompt.Destination == payment.Destination &&
            prompt.Calculate().Due > 0.0m)
        {
            await _invoiceActivator.ActivateInvoicePaymentMethod(invoice.Id, payment.PaymentMethodId, true);
            invoice = await _invoiceRepository.GetInvoice(invoice.Id);
        }

        _eventAggregator.Publish(new InvoiceEvent(invoice, InvoiceEvent.ReceivedPayment) { Payment = payment });
    }

    private static bool GetStatus(MoneroLikePaymentData details, SpeedPolicy speedPolicy) =>
        MoneroRpcListener.ConfirmationsRequired(details, speedPolicy) <= details.ConfirmationCount;
}