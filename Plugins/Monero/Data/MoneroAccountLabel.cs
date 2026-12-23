using System.ComponentModel.DataAnnotations;

namespace BTCPayServer.Plugins.Monero.Data;

public class MoneroAccountLabel
{
    public const int MaxLabelLength = 200;

    [MaxLength(50)]
    public string StoreId { get; set; }

    public long AccountIndex { get; set; }

    [MaxLength(MaxLabelLength)]
    public string Label { get; set; }
}