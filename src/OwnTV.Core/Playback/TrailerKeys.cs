namespace OwnTV.Core.Playback;

/// <summary>Trailer key helpers shared by trailer sources and playback.</summary>
public static class TrailerKeys
{
    public static string? FirstValidKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        foreach (var part in value.Split(','))
        {
            var key = part.Trim();
            if (key.Length > 0)
            {
                return key;
            }
        }

        return null;
    }
}
