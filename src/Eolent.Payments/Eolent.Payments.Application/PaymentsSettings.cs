namespace Eolent.Payments.Application;

/// <summary>The names of the settings of the module (PRD section 9).</summary>
public static class PaymentsSettings
{
    /// <summary>The prefix of the channel defaults, one setting per method: <c>Payments.DefaultChannel.&lt;Method&gt;</c> (for example <c>Payments.DefaultChannel.Cash</c>).</summary>
    public const string DefaultChannelPrefix = "Payments.DefaultChannel.";
}
