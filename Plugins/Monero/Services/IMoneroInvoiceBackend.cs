using System.Threading.Tasks;

using Monero.Daemon.Common;

namespace BTCPayServer.Plugins.Monero.Services;

public sealed record MoneroReservedAddress(string Address, uint Index);

/// <summary>What the payment method handler needs from the active backend when an invoice is created.</summary>
public interface IMoneroInvoiceBackend
{
    Task<GetFeeEstimateResponse> GetFeeEstimate(string cryptoCode);

    /// <summary>Gets a fresh subaddress for this invoice in the given account.</summary>
    Task<MoneroReservedAddress> ReserveAddress(string cryptoCode, long accountIndex, string invoiceId);
}