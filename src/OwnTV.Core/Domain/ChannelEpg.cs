namespace OwnTV.Core.Domain;

/// <summary>
/// Maps an imported channel to its EPG identity. The importer stores
/// <c>{tvg-id}#{url-hash}</c> in the native id, so the part before '#' is the
/// key understood by M3U/XMLTV and by the Stalker EPG endpoint.
/// </summary>
public static class ChannelEpg
{
    public static string Key(Channel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);

        var nativeId = channel.Id.NativeId;
        var separator = nativeId.IndexOf('#');
        return separator > 0 ? nativeId[..separator] : nativeId;
    }
}
