namespace OwnTV.Desktop.App.Views;

/// <summary>Source filter entry; <see cref="Id"/> null means "all sources".</summary>
public sealed record SourceOption(long? Id, string Name);
