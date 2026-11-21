using OwnTV.Core.Domain;

namespace OwnTV.Desktop.App.Views;

/// <summary>Row model for the virtualised channel list.</summary>
public sealed class ChannelListItem(Channel channel, string categoryName)
{
    public Channel Channel { get; } = channel;

    public string Name => Channel.Name;

    public string Category => categoryName;

    public string Kind => Channel.IsRadio ? "Rádio" : "TV";

    public string StreamUrl => Channel.StreamUrl.Split('\n')[0];
}
