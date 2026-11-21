using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Localization;

namespace OwnTV.Desktop.App.Views;

/// <summary>Provider level of the catalog tree.</summary>
public sealed class ProviderNode(long id, string name)
{
    public long Id { get; } = id;

    public string Name { get; } = name;

    public List<CategoryNode> Categories { get; } = [];

    public int ChannelCount { get; set; }
}

/// <summary>Category level, deduced from the provider's playlist groups.</summary>
public sealed class CategoryNode(long id, string name)
{
    public long Id { get; } = id;

    public string Name { get; } = name;

    public List<ChannelNode> Channels { get; } = [];
}

/// <summary>Channel leaf of the catalog tree.</summary>
public sealed class ChannelNode(Channel channel, string categoryName)
{
    public Channel Channel { get; } = channel;

    public string Name => Channel.Name;

    public string Category => categoryName;

    public string Kind => TranslationSource.Instance.Get(
        Channel.IsRadio ? "Main.Radio" : "Main.TV");

    public string? LogoUrl => Channel.LogoUrl;

    public LogoRequest Logo { get; } = new(channel.LogoUrl, channel.Name);

    public string StreamUrl => Channel.StreamUrl.Split('\n')[0];
}
