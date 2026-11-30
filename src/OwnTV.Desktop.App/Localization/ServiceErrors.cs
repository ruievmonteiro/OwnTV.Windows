namespace OwnTV.Desktop.App.Localization;

/// <summary>Maps stable service error codes to the active culture; raw exception text is left as-is.</summary>
public static class ServiceErrors
{
    public static string Format(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return string.Empty;
        }

        var parts = error.Split('|');
        var code = parts[0];
        var isServiceCode =
            code.StartsWith("Recording.Error.", StringComparison.Ordinal) ||
            code.StartsWith("Download.Error.", StringComparison.Ordinal);
        if (!isServiceCode)
        {
            return error;
        }

        return TranslationSource.Instance.Get(code, parts.Skip(1).Cast<object>().ToArray());
    }
}
