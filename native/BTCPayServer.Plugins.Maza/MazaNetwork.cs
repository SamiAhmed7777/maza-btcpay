namespace BTCPayServer.Plugins.Maza;

/// <summary>
/// MazaCoin (MAZA) as a BTCPay chain payment method.
/// 8 decimals (COIN = 100,000,000, Bitcoin fork).
/// </summary>
public class MazaNetwork : BTCPayNetworkBase
{
    public string UriScheme { get; set; } = "maza";
    public int MaxTrackedConfirmation { get; set; } = 10;
}
