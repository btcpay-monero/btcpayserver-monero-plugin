using System;
using System.Threading.Tasks;

using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Monero.Configuration;
using BTCPayServer.Plugins.Monero.Services;
using BTCPayServer.Plugins.Monero.Utils;

using Monero.Daemon.Common;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Monero.Payments;

public class MoneroLikePaymentMethodHandler(
    MoneroLikeSpecificBtcPayNetwork network,
    IMoneroInvoiceBackend invoiceBackend,
    IMoneroSummaryProvider summaries,
    MoneroLikeConfiguration configuration)
    : IPaymentMethodHandler
{
    public JsonSerializer Serializer { get; } = BlobSerializer.CreateSerializer().Serializer;
    public PaymentMethodId PaymentMethodId { get; } = PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);

    bool IsConfigured() => configuration.MoneroLikeConfigurationItems.ContainsKey(network.CryptoCode);

    bool IsReady() => IsConfigured() && summaries.IsAvailable(network.CryptoCode);

    public Task BeforeFetchingRates(PaymentMethodContext context)
    {
        context.Prompt.Currency = network.CryptoCode;
        context.Prompt.Divisibility = network.Divisibility;
        if (context.Prompt.Activated && IsReady())
        {
            var supportedPaymentMethod = ParsePaymentMethodConfig(context.PaymentMethodConfig);
            var cryptoCode = network.CryptoCode;
            try
            {
                context.State = new Prepare
                {
                    GetFeeRate = invoiceBackend.GetFeeEstimate(cryptoCode),
                    ReserveAddress = invoiceId =>
                        invoiceBackend.ReserveAddress(cryptoCode, supportedPaymentMethod.AccountIndex, invoiceId),
                    AccountIndex = supportedPaymentMethod.AccountIndex
                };
            }
            catch (Exception ex)
            {
                context.Logs.Write($"Error in BeforeFetchingRates: {ex.Message}",
                    InvoiceEventData.EventSeverity.Error);
            }
        }

        return Task.CompletedTask;
    }

    public async Task ConfigurePrompt(PaymentMethodContext context)
    {
        if (!IsConfigured())
        {
            throw new PaymentMethodUnavailableException(
                "The Monero backend isn't configured (check BTCPAY_XMR_* settings)");
        }

        if (!summaries.IsAvailable(network.CryptoCode) || context.State is not Prepare moneroPrepare)
        {
            throw new PaymentMethodUnavailableException("Node or wallet not available");
        }

        var invoice = context.InvoiceEntity;
        var feeAtomicRatePerByte = await moneroPrepare.GetFeeRate;
        var address = await moneroPrepare.ReserveAddress(invoice.Id);

        var details = new MoneroLikeOnChainPaymentMethodDetails
        {
            AccountIndex = moneroPrepare.AccountIndex,
            AddressIndex = address.Index,
            InvoiceSettledConfirmationThreshold = ParsePaymentMethodConfig(context.PaymentMethodConfig)
                .InvoiceSettledConfirmationThreshold
        };
        context.Prompt.Destination = address.Address;
        // Multiply by 1500 bytes, which is a reasonable approximate weight of a 1-in/2-out Monero transaction.
        var estimatedFee = feeAtomicRatePerByte.Fee * 1500;
        // Round up to the nearest multiple of QuantizationMask
        var quantizedFee = RoundUpToMask(estimatedFee, feeAtomicRatePerByte.QuantizationMask);
        context.Prompt.PaymentMethodFee = MoneroMoney.Convert(quantizedFee);
        context.Prompt.Details = JObject.FromObject(details, Serializer);
        context.TrackedDestinations.Add(address.Address);
    }

    private static long RoundUpToMask(long value, long mask)
    {
        if (mask <= 1)
        {
            return value;
        }

        var remainder = value % mask;
        return remainder == 0 ? value : value + (mask - remainder);
    }

    private MoneroPaymentPromptDetails ParsePaymentMethodConfig(JToken config)
    {
        return config.ToObject<MoneroPaymentPromptDetails>(Serializer) ??
               throw new FormatException($"Invalid {nameof(MoneroLikePaymentMethodHandler)}");
    }

    object IPaymentMethodHandler.ParsePaymentMethodConfig(JToken config)
    {
        return ParsePaymentMethodConfig(config);
    }

    public class Prepare
    {
        public Task<GetFeeEstimateResponse> GetFeeRate;
        public Func<string, Task<MoneroReservedAddress>> ReserveAddress;

        public long AccountIndex { get; init; }
    }

    public MoneroLikeOnChainPaymentMethodDetails ParsePaymentPromptDetails(JToken details)
    {
        return details.ToObject<MoneroLikeOnChainPaymentMethodDetails>(Serializer);
    }

    object IPaymentMethodHandler.ParsePaymentPromptDetails(JToken details)
    {
        return ParsePaymentPromptDetails(details);
    }

    public MoneroLikePaymentData ParsePaymentDetails(JToken details)
    {
        return details.ToObject<MoneroLikePaymentData>(Serializer) ??
               throw new FormatException($"Invalid {nameof(MoneroLikePaymentMethodHandler)}");
    }

    object IPaymentMethodHandler.ParsePaymentDetails(JToken details)
    {
        return ParsePaymentDetails(details);
    }
}