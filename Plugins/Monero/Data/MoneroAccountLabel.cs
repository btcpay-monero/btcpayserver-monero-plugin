using System.ComponentModel.DataAnnotations;

namespace BTCPayServer.Plugins.Monero.Data;

public class MoneroAccountLabel
{
    [MaxLength(50)]
    public string StoreId { get; set; }

    public long AccountIndex { get; set; }

    [MaxLength(200)]
    public string Label { get; set; }
}