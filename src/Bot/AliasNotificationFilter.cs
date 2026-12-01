using System.Globalization;

public static class AliasNotificationFilter
{
    public static bool TryNormalize(string? value, out string filter)
    {
        filter = "0";
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var flags) || flags is < 0 or > 31)
            return false;
        filter = flags.ToString(CultureInfo.InvariantCulture);
        return true;
    }
}
