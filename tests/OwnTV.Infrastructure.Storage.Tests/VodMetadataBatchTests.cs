using OwnTV.Core.Domain;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class VodMetadataBatchTests
{
    [Fact]
    public async Task ListMetadataAsync_ReturnsOnlyRequestedKeys()
    {
        using var temp = await TempDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var store = new SqliteVodLibraryStore(temp.Database);
        var metadata = new VodMetadata(
            "1:m:a",
            TitleArtUrl: "https://host/poster.jpg",
            Rating: 7.5,
            Year: 2024);
        await store.SaveMetadataAsync(metadata, ct);
        await store.SaveMetadataAsync(
            new VodMetadata("1:m:b", TitleArtUrl: "https://host/other.jpg"), ct);

        var result = await store.ListMetadataAsync(["1:m:a", "1:m:missing", "1:m:a"], ct);

        var item = Assert.Single(result);
        Assert.Equal(metadata.TitleArtUrl, item.Value.TitleArtUrl);
        Assert.Equal(7.5, item.Value.Rating);
        Assert.Equal(2024, item.Value.Year);
    }
}
