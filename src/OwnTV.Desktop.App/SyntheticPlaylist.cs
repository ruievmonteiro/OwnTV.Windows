using System.Globalization;
using System.Text;

namespace OwnTV.Desktop.App;

/// <summary>
/// Generates a large deterministic playlist. Used by the 50k UI gate and by the
/// <c>--seed-synthetic</c> CLI switch.
/// </summary>
public static class SyntheticPlaylist
{
    public static string Build(int count, int groups = 40)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(groups);

        var builder = new StringBuilder(count * 130);
        builder.AppendLine("#EXTM3U");

        for (var i = 0; i < count; i++)
        {
            var number = i.ToString("00000", CultureInfo.InvariantCulture);
            builder.Append("#EXTINF:-1 tvg-id=\"synthetic-")
                .Append(i.ToString(CultureInfo.InvariantCulture))
                .Append("\" tvg-logo=\"https://picsum.photos/seed/")
                .Append((i % 100).ToString(CultureInfo.InvariantCulture))
                .Append("/120/90\" group-title=\"Grupo ")
                .Append((i % groups).ToString("00", CultureInfo.InvariantCulture))
                .Append("\",Canal ")
                .Append(number)
                .AppendLine();
            builder.Append("https://stream.example/synthetic/")
                .Append(i.ToString(CultureInfo.InvariantCulture))
                .AppendLine(".m3u8");
        }

        return builder.ToString();
    }
}
