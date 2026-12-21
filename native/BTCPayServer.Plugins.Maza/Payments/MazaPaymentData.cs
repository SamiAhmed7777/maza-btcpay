namespace BTCPayServer.Plugins.Maza.Payments;

public class MazaPaymentData
{
    public string TransactionId { get; set; } = string.Empty;
    public string BlockHash { get; set; } = string.Empty;
    public long BlockHeight { get; set; }
    public int ConfirmationCount { get; set; }
    public long OutputIndex { get; set; }
    public long AmountUnits { get; set; }
    public int? InvoiceSettledConfirmationThreshold { get; set; }
}
