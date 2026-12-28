namespace api.Exchanges.Bybit;
public class BybitSettings
{
    public bool UseTestnet { get; set; } = false;
    public int BackfillWindowsPerCycle { get; set; } = 4;
}
