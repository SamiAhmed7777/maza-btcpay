namespace Maza.InvoicePolicy;

/// <summary>
/// Classification of a MAZA transaction's chain evidence. Only mempool
/// transactions and canonical-block transactions may settle; unknown or
/// non-canonical evidence must stay unsettled.
/// </summary>
public enum SettlementState
{
    Mempool,
    CanonicalBlock,
    NonCanonicalBlock,
    Unknown
}

public static class SettlementDecision
{
    public static bool CanSettle(SettlementState state, int confirmations, int requiredConfirmations)
    {
        if (confirmations < 0 || requiredConfirmations < 0)
        {
            return false;
        }
        return state switch
        {
            SettlementState.Mempool => requiredConfirmations == 0,
            SettlementState.CanonicalBlock => confirmations >= Math.Max(1, requiredConfirmations),
            _ => false
        };
    }
}
