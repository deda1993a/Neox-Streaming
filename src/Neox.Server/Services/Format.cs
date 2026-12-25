using System.Globalization;

namespace Neox.Server.Services;

public static class Format
{
    /// <summary>"1 h 23 min" or "45 min".</summary>
    public static string Length(double seconds)
    {
        var minutes = (int)Math.Round(seconds / 60);
        return minutes switch
        {
            < 1 => "under 1 min",
            < 60 => $"{minutes} min",
            _ => minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes / 60} h {minutes % 60} min",
        };
    }

    public static string Bytes(long bytes) => bytes switch
    {
        >= 1_000_000_000 => (bytes / 1e9).ToString("0.0", CultureInfo.InvariantCulture) + " GB",
        >= 1_000_000 => (bytes / 1e6).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
        _ => (bytes / 1e3).ToString("0", CultureInfo.InvariantCulture) + " kB",
    };

    public static string Days(int mask)
    {
        string[] names = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];
        return mask switch
        {
            0b1111111 => "Every day",
            0b0011111 => "Mon to Fri",
            0b1100000 => "Sat and Sun",
            _ => string.Join(", ", names.Where((_, i) => (mask >> i & 1) == 1)),
        };
    }
}
