using OwnTV.Core.F2;

namespace OwnTV.Infrastructure.Network;

/// <summary>Translates F2 proxy settings into mpv options without ever logging credentials.</summary>
public static class MpvNetworkOptions
{
    public static IEnumerable<(string Key, string Value)> ForProxy(ProxyConfig config)
    {
        if (!config.Usable) yield break;
        yield return ("http-proxy", config.ToMpvProxy()!);
    }
}
