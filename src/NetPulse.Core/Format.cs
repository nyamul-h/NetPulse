using System.Globalization;

namespace NetPulse.Core;

public enum SpeedUnit { Auto, KB, MB, GB, Bits }

public static class Format
{
    static readonly string[] Sizes = { "B", "KB", "MB", "GB", "TB" };

    public static string Bytes(double bytes)
    {
        int i = 0;
        while (bytes >= 1023.95 && i < Sizes.Length - 1) { bytes /= 1024; i++; }
        return bytes.ToString(i == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + Sizes[i];
    }

    public static string Speed(double bytesPerSecond, SpeedUnit unit = SpeedUnit.Auto)
    {
        var c = CultureInfo.InvariantCulture;
        switch (unit)
        {
            case SpeedUnit.KB: return (bytesPerSecond / 1024).ToString("0.0", c) + " KB/s";
            case SpeedUnit.MB: return (bytesPerSecond / 1048576).ToString("0.00", c) + " MB/s";
            case SpeedUnit.GB: return (bytesPerSecond / 1073741824).ToString("0.000", c) + " GB/s";
            case SpeedUnit.Bits:
                double bits = bytesPerSecond * 8;
                if (bits >= 1e9) return (bits / 1e9).ToString("0.00", c) + " Gbps";
                if (bits >= 1e6) return (bits / 1e6).ToString("0.00", c) + " Mbps";
                return (bits / 1e3).ToString("0.0", c) + " Kbps";
            default:
                // Auto never goes below KB/s, so the readout does not jump between B and KB.
                if (bytesPerSecond < 1023.95 * 1024) return Speed(bytesPerSecond, SpeedUnit.KB);
                if (bytesPerSecond < 1023.95 * 1048576) return Speed(bytesPerSecond, SpeedUnit.MB);
                return Speed(bytesPerSecond, SpeedUnit.GB);
        }
    }

    /// <summary>At most four characters, for the 32px tray icon. Always bytes: K, M or G per second.</summary>
    public static string Compact(double bytesPerSecond)
    {
        var c = CultureInfo.InvariantCulture;
        double k = bytesPerSecond / 1024;
        if (k < 999.5) return Math.Round(k).ToString(c) + "K";
        double m = k / 1024;
        if (m < 9.95) return m.ToString("0.0", c) + "M";
        if (m < 999.5) return Math.Round(m).ToString(c) + "M";
        return (m / 1024).ToString("0.0", c) + "G";
    }
}
