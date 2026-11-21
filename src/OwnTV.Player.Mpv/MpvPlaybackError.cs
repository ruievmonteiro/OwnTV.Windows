namespace OwnTV.Player.Mpv;

/// <summary>
/// Maps the libmpv <c>end_file</c> event into a user-facing error. Reason 4 is
/// <c>MPV_END_FILE_REASON_ERROR</c>; a negative error is an mpv error code.
/// Descriptions are managed so the mapping works without loading the native DLL.
/// </summary>
public static class MpvPlaybackError
{
    private const int ReasonError = 4;

    public static string? FromEndFile(int reason, int error)
    {
        if (error < 0)
        {
            return $"Falha no stream: {Describe(error)}";
        }

        return reason == ReasonError
            ? "Falha no stream: o portal não devolveu dados de vídeo."
            : null;
    }

    private static string Describe(int error) => error switch
    {
        -2 => "não foi possível abrir o stream",
        -3 => "falha ao ler dados do stream",
        -5 => "formato de stream inválido",
        -15 => "falha ao carregar o stream",
        -17 => "sem dados de vídeo disponíveis",
        -19 => "stream não suportado",
        -21 => "erro de rede ou do portal",
        _ => $"erro mpv {error}"
    };
}
