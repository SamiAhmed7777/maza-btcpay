namespace BTCPayServer.Plugins.Maza.Configuration;

public class MazaConfigurationItem
{
    public Uri? DaemonRpcUri { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? WalletName { get; set; }
}

public class MazaConfiguration
{
    public Dictionary<string, MazaConfigurationItem> Items { get; } = new();

    public MazaConfigurationItem? Get(string cryptoCode)
    {
        return Items.TryGetValue(cryptoCode, out var item) ? item : null;
    }
}
