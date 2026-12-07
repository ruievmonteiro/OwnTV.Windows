using System.Windows.Media;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;

namespace OwnTV.Desktop.App.Views;

/// <summary>How a settings row renders its value on the right.</summary>
public enum SettingValueKind
{
    None,
    Switch,
    Choice,
    Opens,
    Stepper,
    Segmented,
    Saved,
    Action,
    Tag,
    Text,
}

/// <summary>One row of a settings page, mirroring the mobile app's SettingItem.</summary>
public sealed class SettingRowInfo
{
    public required string Key { get; init; }
    public required string Title { get; init; }
    public string? Line { get; init; }
    public string Value { get; set; } = string.Empty;
    public SettingValueKind Kind { get; init; }
    public Geometry Icon { get; init; } = OwnTVIcons.Settings;
    /// <summary>group:slug or leaf:slug. Null means no action on Windows.</summary>
    public string? Target { get; init; }
    public IReadOnlyList<string> Choices { get; init; } = [];
    /// <summary>True when the row edits its value in place instead of opening a separate page.</summary>
    public bool Inline { get; set; }
    public bool Enabled => Target is not null || Inline;
}

/// <summary>A heading and its rows inside a group page.</summary>
public sealed class SettingSectionInfo
{
    public string? Title { get; init; }
    public string? Note { get; init; }
    public List<SettingRowInfo> Rows { get; } = [];
}

/// <summary>One of the twelve Stage settings groups.</summary>
public sealed class SettingsGroupInfo
{
    public required string Slug { get; init; }
    public required string Title { get; init; }
    public required string Summary { get; init; }
    public Geometry Icon { get; init; } = OwnTVIcons.Settings;
    public List<SettingSectionInfo> Sections { get; } = [];
    public string Route => "group:" + Slug;
    public int Count => Sections.Sum(section => section.Rows.Count);
}

/// <summary>A full settings page reached from a group row (Playlists, Fonts, Language, ...).</summary>
public sealed class SettingsLeafInfo
{
    public required string Slug { get; init; }
    public required string Title { get; init; }
    public required string GroupTitle { get; init; }
    public Geometry Icon { get; init; } = OwnTVIcons.Settings;
    public List<SettingSectionInfo> Sections { get; } = [];
    public string Route => "leaf:" + Slug;
    public int Count => Sections.Sum(section => section.Rows.Count);
}

/// <summary>
/// The Stage settings tree. Rows that have no Windows counterpart carry no target and are drawn
/// disabled, so the layout stays faithful to OwnTV Mobile without pretending to work.
/// </summary>
public static class SettingsCatalog
{
    public static IReadOnlyList<SettingsGroupInfo> Groups { get; private set; } = BuildGroups();
    public static IReadOnlyList<SettingsLeafInfo> Leaves { get; private set; } = BuildLeaves();

    /// <summary>Rebuild labels after the interface language changes.</summary>
    public static void Reload()
    {
        Groups = BuildGroups();
        Leaves = BuildLeaves();
    }

    public static SettingsGroupInfo? FindGroup(string slug) => Groups.FirstOrDefault(g => g.Slug == slug);
    public static SettingsLeafInfo? FindLeaf(string slug) => Leaves.FirstOrDefault(l => l.Slug == slug);

    private static bool IsPt => TranslationSource.Instance.Culture.Name.StartsWith("pt", StringComparison.OrdinalIgnoreCase);

    private static string L(string pt, string en) => IsPt ? pt : en;

    private static SettingRowInfo R(
        string key, string title, string? line, SettingValueKind kind, string value, Geometry icon,
        string? target = null, params string[] choices) => new()
    {
        Key = key,
        Title = title,
        Line = line,
        Kind = kind,
        Value = value,
        Icon = icon,
        Target = target,
        Choices = choices,
    };

    private static SettingRowInfo I(SettingRowInfo row)
    {
        row.Inline = true;
        return row;
    }

    private static SettingSectionInfo S(string? title, params SettingRowInfo[] rows)
    {
        var section = new SettingSectionInfo { Title = title };
        section.Rows.AddRange(rows);
        return section;
    }

    private static string OnOff(bool on) => L(on ? "Ativado" : "Desativado", on ? "On" : "Off");

    private static List<SettingsGroupInfo> BuildGroups()
    {
        var groups = new List<SettingsGroupInfo>();

        groups.Add(new SettingsGroupInfo
        {
            Slug = "quick",
            Title = L("Rápido", "Quick"),
            Summary = L("As definições que fixaste", "Your pinned settings"),
            Icon = OwnTVIcons.Star,
        });

        groups.Add(Group("profile", L("Perfil", "Profile"), L("Perfis e acesso", "Profiles and access"), OwnTVIcons.Profile,
            S(L("Perfis", "Profiles"),
                R("profile_add", L("Adicionar perfil", "Add a profile"), L("Cria um perfil novo", "Create a new profile"), SettingValueKind.Opens, L("Adicionar", "Add"), OwnTVIcons.Add, "leaf:profiles"),
                R("profile_one", L("Perfil atual", "Current profile"), L("Em utilização", "In use"), SettingValueKind.Opens, "", OwnTVIcons.Profile, "leaf:profiles"),
                R("profile_lock", L("Bloquear definições", "Lock settings"), L("Pedir PIN do perfil ao abrir", "Ask for the profile PIN on open"), SettingValueKind.Opens, OnOff(false), OwnTVIcons.Lock, "leaf:profile-lock"),
                R("profile_parental", L("Controlo parental", "Parental controls"), L("Perfis infantis e categorias bloqueadas", "Kids profiles and locked categories"), SettingValueKind.Opens, "", OwnTVIcons.Lock, "leaf:parental"))));

        groups.Add(Group("sources", L("Fontes e guia", "Sources & guide"), L("Playlists, EPG e catch-up", "Playlists, EPG and catch-up"), OwnTVIcons.Playlist,
            S(L("Fontes", "Sources"),
                R("playlists", L("Listas de reprodução", "Playlists"), L("Adicionar, re-sincronizar ou remover M3U / Xtream / Stalker", "Add, re-sync or remove M3U / Xtream / Stalker"), SettingValueKind.Opens, "0 playlists", OwnTVIcons.Layers, "leaf:playlists"),
                R("epg_sources", L("Fontes de EPG", "EPG Sources"), L("Adicionar feeds XMLTV para o guia TV", "Add XMLTV guide feeds for the TV Guide"), SettingValueKind.Opens, "0 feeds", OwnTVIcons.Guide, "leaf:epg-sources")),
            S(L("Guia e catch-up", "Guide & catch-up"),
                R("epg_time_offset", L("Desfasamento EPG", "EPG time offset"), L("Deslocar o guia quando a fonte tem horários errados", "Shift the whole guide when a feed's times are off"), SettingValueKind.Opens, L("Desativado", "Off"), OwnTVIcons.Guide),
                R("reminders", L("Lembretes do programa", "Program reminders"), L("O que acontece quando um lembrete vence", "What happens when a reminder is due"), SettingValueKind.Opens, L("Perguntar para mudar", "Ask to switch"), OwnTVIcons.Bell, "leaf:schedule"),
                R("reminder_time", L("Tempo de lembrete", "Reminder time"), L("Quanto antes o lembrete avisa", "How early a reminder comes"), SettingValueKind.Opens, L("5 min antes", "5 min before"), OwnTVIcons.Clock),
                R("guide_days_to_keep", L("Dias do guia a manter", "Guide days to keep"), L("Quantos dias à frente o guia mantém", "How many days ahead the guide keeps"), SettingValueKind.Opens, L("7 dias", "7 days"), OwnTVIcons.Calendar),
                R("catchup", L("Catch-up", "Catch-up"), L("Fuso horário usado nos arquivos catch-up", "The time zone catch-up archives run on"), SettingValueKind.Opens, L("Automático", "Automatic"), OwnTVIcons.VolumeHigh, "leaf:catchup-sources"),
                R("catchup_timezone_per_playlist", L("Fuso horário catch-up por lista", "Catch-up time zone per playlist"), L("Substituir o fuso horário por lista", "Override the time zone for one playlist"), SettingValueKind.Opens, L("Desativado", "Off"), OwnTVIcons.Layers, "leaf:catchup-sources"))));

        groups.Add(Group("appearance", L("Aparência", "Appearance"), L("Tema, cores e transições", "Theme, colours and transitions"), OwnTVIcons.Palette,
            S(null,
                I(R("theme", L("Tema", "Theme"), L("Escuro, claro ou sistema", "Dark, light or system"), SettingValueKind.Segmented, L("Escuro", "Dark"), OwnTVIcons.Palette, null,
                    L("Sistema", "System"), L("Escuro", "Dark"), L("Claro", "Light"))),
                I(R("accent", L("Cor de destaque", "Accent colour"), L("Cor dos controlos ativos", "Colour of active controls"), SettingValueKind.Choice, L("Turquesa", "Teal"), OwnTVIcons.Palette, null,
                    L("Turquesa", "Teal"), L("Azul", "Blue"), L("Violeta", "Violet"), L("Verde", "Green"), L("Âmbar", "Amber"))),
                R("focus_highlight", L("Realce de seleção", "Selection highlight"), L("Cor e espessura do anel", "Ring colour and width"), SettingValueKind.Opens, L("Normal", "Normal"), OwnTVIcons.Star, "leaf:highlight"),
                R("glass", L("Fundo e transparência", "Background & glass"), L("Imagem, desfoque e opacidade", "Picture, blur and opacity"), SettingValueKind.Opens, L("Simples · 0%", "Plain · 0%"), OwnTVIcons.Layers, "leaf:glass"),
                R("fonts", L("Fontes", "Fonts"), L("Tamanho e família", "Size and family"), SettingValueKind.Opens, L("Sistema · 100%", "System · 100%"), OwnTVIcons.Edit, "leaf:fonts"),
                I(R("popup_size", L("Tamanho dos popups", "Popup size"), L("Escala das janelas flutuantes", "Floating window scale"), SettingValueKind.Stepper, "100%", OwnTVIcons.Expand)),
                I(R("ui_scale", L("Escala da interface", "UI scale"), L("Ajusta toda a interface", "Scales the whole interface"), SettingValueKind.Stepper, "100%", OwnTVIcons.Expand)),
                I(R("ambient_glow", L("Brilho ambiente", "Ambient glow"), L("Luz suave atrás dos painéis", "Soft light behind panels"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Star)),
                I(R("animations", L("Animações", "Animations"), L("Transições da interface", "Interface transitions"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Refresh)))));

        groups.Add(Group("layout", L("Layout", "Layout"), L("Navegação, Início e listas", "Navigation, Home and lists"), OwnTVIcons.Grid,
            S(null,
                I(R("live_opens_in", L("Ao vivo abre em", "Live opens in"), L("Vista de lista ou guia", "List or guide view"), SettingValueKind.Segmented, L("Lista", "List"), OwnTVIcons.LiveTv, null, L("Lista", "List"), L("Guia", "Guide"))),
                I(R("vod_view", L("Vista de filmes e séries", "VOD view"), L("Grelha ou lista", "Grid or list"), SettingValueKind.Segmented, L("Grelha", "Grid"), OwnTVIcons.Grid, null, L("Lista", "List"), L("Grelha", "Grid"))),
                R("home", L("Ecrã inicial", "Home screen"), L("Linhas visíveis e ordem", "Visible rows and order"), SettingValueKind.Opens, "4", OwnTVIcons.Home, "leaf:home"),
                R("browsing", L("Listas de navegação", "Browsing lists"), L("Lembrar categoria e item", "Remember category and item"), SettingValueKind.Opens, L("Categorias", "Categories"), OwnTVIcons.History, "leaf:browsing"),
                R("content_menus", L("Menus de conteúdo", "Content menus"), L("Ações nos cartões", "Actions on cards"), SettingValueKind.Opens, "", OwnTVIcons.More, "leaf:content-menus"),
                I(R("guide_size", L("Tamanho do guia", "Guide size"), L("Densidade das linhas", "Row density"), SettingValueKind.Stepper, "100%", OwnTVIcons.Guide)))));

        groups.Add(Group("content", L("Conteúdo", "Content"), L("Metadados e legendas", "Metadata and subtitles"), OwnTVIcons.Folder,
            S(null,
                R("customize", L("Personalizar", "Customize"), L("Categorias e itens ocultos", "Hidden categories and items"), SettingValueKind.Opens, "", OwnTVIcons.Edit, "leaf:customize"),
                R("metadata", L("Metadados", "Metadata"), L("Fonte e idioma", "Source and language"), SettingValueKind.Opens, L("Desativado", "Off"), OwnTVIcons.Info, "leaf:metadata"),
                R("open_subtitles", L("OpenSubtitles", "OpenSubtitles"), L("Pesquisa e sessão", "Search and sign-in"), SettingValueKind.Opens, L("Sessão encerrada", "Signed out"), OwnTVIcons.Subtitles, "leaf:open-subtitles"),
                R("delete_subtitles", L("Apagar legendas", "Delete subtitles"), L("Remove ficheiros descarregados", "Remove downloaded files"), SettingValueKind.Action, L("Apagar", "Delete"), OwnTVIcons.Close, "leaf:delete-subtitles"))));

        groups.Add(Group("player", L("Reprodutor", "Player"), L("Vídeo, áudio e controlos", "Video, audio and controls"), OwnTVIcons.PlayCircle,
            S(L("Reprodução", "Playback"),
                I(R("autoplay", L("Reprodução automática", "Autoplay"), L("Continuar após o fim", "Keep playing after the end"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Play)),
                I(R("resume", L("Retomar", "Resume"), L("Continuar onde ficou", "Continue where you left off"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.History)),
                I(R("pause_seek", L("Pausa ao procurar", "Pause on seek"), L("Durante a procura", "While scrubbing"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Pause)),
                R("latency", L("Latência ao vivo", "Live latency"), L("Atraso do fluxo", "Stream delay"), SettingValueKind.Opens, L("Baixa", "Low"), OwnTVIcons.LiveTv, "leaf:latency"),
                R("playback", L("Velocidade e saltos", "Speed and skips"), L("Reprodução e TheIntroDB", "Playback and TheIntroDB"), SettingValueKind.Opens, L("1×", "1×"), OwnTVIcons.Play, "leaf:playback"),
                R("external_player", L("Reprodutor externo", "External player"), L("Aplicação para certos formatos", "App for certain formats"), SettingValueKind.Opens, L("Desativado", "Off"), OwnTVIcons.Expand, "leaf:external-player")),
            S(L("Controlos", "Controls"),
                I(R("gestures", L("Gestos", "Gestures"), L("Roda: volume · Shift+roda: brilho", "Wheel: volume · Shift+wheel: brightness"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Tune)),
                I(R("seek_step", L("Passo de procura", "Seek step"), L("Segundos por toque", "Seconds per tap"), SettingValueKind.Stepper, "10 s", OwnTVIcons.Forward)),
                I(R("volume_step", L("Passo de volume", "Volume step"), L("Incremento de volume", "Volume increment"), SettingValueKind.Stepper, "5", OwnTVIcons.VolumeHigh)),
                I(R("persist_choices", L("Escolhas guardadas", "Saved choices"), L("Faixas por conteúdo", "Tracks per item"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Settings)))));

        groups.Add(Group("picture", L("Imagem", "Picture"), L("Escala, HDR e aspeto", "Scaling, HDR and aspect"), OwnTVIcons.Expand,
            S(L("Imagem", "Picture"),
                I(R("aspect", L("Modo de aspeto", "Aspect mode"), L("Ajustar ou preencher", "Fit or fill"), SettingValueKind.Choice, L("Ajustar", "Fit"), OwnTVIcons.Aspect, null,
                    L("Ajustar", "Fit"), L("Preencher", "Fill"), L("Esticar", "Stretch"), L("Original", "Original"), "16:9", "4:3")),
                I(R("zoom", L("Zoom", "Zoom"), L("Ampliação do vídeo", "Video magnification"), SettingValueKind.Stepper, "100%", OwnTVIcons.Expand)),
                I(R("hdr", L("HDR", "HDR"), L("Preferir SDR", "Prefer SDR"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Palette)),
                I(R("fps", L("Taxa de fotogramas", "Frame rate"), L("Limite de reprodução", "Playback limit"), SettingValueKind.Choice, L("Automático", "Automatic"), OwnTVIcons.Refresh, null,
                    L("Automático", "Automatic"), "24", "30", "50", "60")),
                I(R("brightness", L("Brilho", "Brightness"), L("Ajuste de saída", "Output adjustment"), SettingValueKind.Stepper, "50%", OwnTVIcons.Palette)))));

        groups.Add(Group("sound", L("Som e legendas", "Sound & subtitles"), L("Áudio, legendas e aparência", "Audio, subtitles and appearance"), OwnTVIcons.Headphones,
            S(L("Áudio", "Audio"),
                I(R("audio_track", L("Faixa de áudio", "Audio track"), L("Idioma preferido", "Preferred language"), SettingValueKind.Choice, L("Automático", "Automatic"), OwnTVIcons.Audio, null,
                    L("Automático", "Automatic"), L("Desativado", "Off"), L("Português", "Portuguese"), L("Inglês", "English"))),
                I(R("passthrough", L("Passagem direta", "Passthrough"), L("Áudio digital não processado", "Unprocessed digital audio"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Audio)),
                I(R("volume_boost", L("Reforço de volume", "Volume boost"), L("Ampliar áudio baixo", "Amplify quiet audio"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.VolumeHigh))),
            S(L("Legendas", "Subtitles"),
                I(R("subtitle_track", L("Faixa de legendas", "Subtitle track"), L("Idioma preferido", "Preferred language"), SettingValueKind.Choice, L("Automático", "Automatic"), OwnTVIcons.Subtitles, null,
                    L("Automático", "Automatic"), L("Desativado", "Off"), L("Português", "Portuguese"), L("Inglês", "English"))),
                R("subtitle_appearance", L("Aparência das legendas", "Subtitle appearance"), L("Tamanho, cor e posição", "Size, colour and position"), SettingValueKind.Opens, "100%", OwnTVIcons.Subtitles, "leaf:subtitle-appearance"),
                R("subtitle_search", L("Pesquisar legendas", "Search subtitles"), L("Ficheiros locais", "Local files"), SettingValueKind.Opens, L("Pesquisar", "Search"), OwnTVIcons.Search, "leaf:open-subtitles"),
                R("delete_subtitles_row", L("Apagar legendas", "Delete subtitles"), L("Ficheiros descarregados", "Downloaded files"), SettingValueKind.Action, L("Apagar", "Delete"), OwnTVIcons.Close, "leaf:delete-subtitles"))));

        groups.Add(Group("live", L("TV ao vivo", "Live TV"), L("Canais, guia e gravações", "Channels, guide and recordings"), OwnTVIcons.LiveTv,
            S(L("Canais", "Channels"),
                I(R("channel_numbers", L("Números de canal", "Channel numbers"), L("Mostrar no ecrã", "Show on screen"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.LiveTv)),
                I(R("channel_logos", L("Logótipos dos canais", "Channel logos"), L("Imagens no guia", "Images in the guide"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Playlist)),
                R("category_order", L("Ordem das categorias", "Category order"), L("Organizar canais", "Organise channels"), SettingValueKind.Opens, "", OwnTVIcons.Playlist, "leaf:category-order")),
            S(L("Guia", "Guide"),
                R("guide_density", L("Densidade do guia", "Guide density"), L("Tamanho das linhas", "Row size"), SettingValueKind.Opens, "100%", OwnTVIcons.Guide, "leaf:guide-density"),
                I(R("guide_follow_live", L("Seguir o direto", "Follow live"), L("Manter o programa atual", "Keep the current programme"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.LiveTv)),
                I(R("guide_catchup", L("Programas passados", "Past programmes"), L("Abrir do início", "Open from the start"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Catchup)))));

        groups.Add(Group("watching", L("Ver e gravar", "Watching & recording"), L("Histórico, gravações e lembretes", "History, recordings and reminders"), OwnTVIcons.Rec,
            S(L("Histórico", "History"),
                I(R("watch_history", L("Histórico de visualização", "Watch history"), L("Guardar o que viste", "Remember what you watched"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.History)),
                R("keep_watching", L("Continuar a ver", "Keep watching"), L("Linhas no ecrã inicial", "Rows on the home screen"), SettingValueKind.Opens, "3", OwnTVIcons.Home, "leaf:keep-watching"),
                R("clear_history", L("Limpar histórico", "Clear history"), L("Remove todos os registos", "Remove all entries"), SettingValueKind.Action, L("Limpar", "Clear"), OwnTVIcons.Close, "leaf:clear-history")),
            S(L("Gravações", "Recordings"),
                R("recordings", L("Gravações", "Recordings"), L("Programas gravados", "Recorded programmes"), SettingValueKind.Opens, "0", OwnTVIcons.Rec, "leaf:recordings"),
                R("schedule", L("Agendar gravação", "Schedule recording"), L("A partir do guia", "From the guide"), SettingValueKind.Opens, "", OwnTVIcons.Calendar, "leaf:schedule"),
                R("storage", L("Pasta das transferências", "Download folder"), L("Onde guardar vídeos", "Where videos are saved"), SettingValueKind.Opens, "", OwnTVIcons.Folder, "leaf:storage"),
                I(R("wifi_only", L("Transferir só por Wi-Fi", "Download over Wi-Fi only"), L("Evitar dados móveis", "Avoid mobile data"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Downloads)),
                I(R("reminder_lead", L("Antecedência do lembrete", "Reminder lead"), L("Antes do programa", "Before the programme"), SettingValueKind.Choice, L("5 min", "5 min"), OwnTVIcons.Calendar, null,
                    L("Ao início", "At start"), L("1 min", "1 min"), L("5 min", "5 min"))),
                I(R("download_connections", L("Ligações por transferência", "Connections per download"), L("Aceleração por intervalos", "Ramp up while it helps"), SettingValueKind.Stepper, "8", OwnTVIcons.Downloads)),
                I(R("download_provider_cap", L("Limite por fornecedor", "Provider cap"), L("Respeitar o servidor", "Respect the server"), SettingValueKind.Stepper, "4", OwnTVIcons.Downloads)))));

        groups.Add(Group("app", L("Aplicação", "App"), L("Idioma, rede e atualizações", "Language, network and updates"), OwnTVIcons.Info,
            S(L("Aplicação", "Application"),
                R("sports", L("Desporto", "Sports"), L("Ligas, equipas e alertas", "Leagues, teams and alerts"), SettingValueKind.Opens, "", OwnTVIcons.Star, "leaf:sports"),
                R("language", L("Idioma", "Language"), L("Idioma da interface", "Interface language"), SettingValueKind.Opens,
                    TranslationSource.Instance.Get("Settings.App.LanguageEnglish"), OwnTVIcons.Translate, "leaf:language"),
                I(R("clock", L("Relógio do overlay", "Overlay clock"), L("Mostrar relógio digital", "Show a digital clock"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Clock)),
                R("clock_size", L("Tamanho do relógio", "Clock size"), L("Fonte do relógio no overlay", "Overlay clock font"), SettingValueKind.Opens, "36", OwnTVIcons.Edit, "leaf:clock"),
                R("settings_lock", L("Bloquear definições", "Lock settings"), L("Proteger com PIN", "Protect with a PIN"), SettingValueKind.Opens, OnOff(false), OwnTVIcons.Lock, "leaf:app-lock"),
                R("updates", L("Atualizações", "Updates"), L("Verificar e instalar", "Check and install"), SettingValueKind.Opens, "", OwnTVIcons.Refresh, "leaf:updates")),
            S(L("Rede", "Network"),
                R("proxy", L("Proxy", "Proxy"), L("Servidor HTTP", "HTTP server"), SettingValueKind.Opens, L("Desativado", "Off"), OwnTVIcons.Translate, "leaf:proxy"),
                R("dns", L("DNS", "DNS"), L("DNS sobre HTTPS", "DNS over HTTPS"), SettingValueKind.Opens, L("Desativado", "Off"), OwnTVIcons.Translate, "leaf:dns")),
            S(L("Diagnóstico", "Diagnostics"),
                R("measured_stats", L("Estatísticas medidas", "Measured stats"), L("Tempos de reprodução", "Playback timings"), SettingValueKind.Opens, OnOff(false), OwnTVIcons.Tune, "leaf:app-diagnostics"),
                R("logging", L("Registo detalhado", "Detailed logging"), L("Logs de reprodução", "Playback logs"), SettingValueKind.Opens, OnOff(false), OwnTVIcons.Edit, "leaf:app-diagnostics")),
            S(L("Avançado", "Advanced"),
                R("advanced_sources", L("Filtros de catálogo", "Catalog filters"), L("Regex e categorias ocultas", "Regex and hidden categories"), SettingValueKind.Opens, "", OwnTVIcons.Folder, "leaf:source-filters"),
                R("advanced_app", L("Aplicação e dados", "App & data"), L("Versão e caminhos", "Version and paths"), SettingValueKind.Opens, "", OwnTVIcons.Info, "leaf:app-info"),
                R("advanced_tmdb", L("TMDB API", "TMDB API"), L("Chave da API TMDB", "TMDB API key"), SettingValueKind.Opens, "", OwnTVIcons.Info, "leaf:tmdb-api")),
            S(L("Funcionalidades", "Features"),
                I(R(FeatureFlags.Key(RolloutFeature.F2), L("Fontes e guia", "Sources & guide"), L("Playlists, EPG e catch-up", "Playlists, EPG and catch-up"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Playlist)),
                I(R(FeatureFlags.Key(RolloutFeature.F3), L("Reprodução", "Playback"), L("Engine mpv e controlos", "mpv engine and controls"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Play)),
                I(R(FeatureFlags.Key(RolloutFeature.F4A), L("Informação e legendas", "Info & subtitles"), L("Propriedades e legendas locais", "Properties and local subtitles"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Subtitles)),
                I(R(FeatureFlags.Key(RolloutFeature.F5), L("Biblioteca e gravações", "Library & recordings"), L("Descargas, lembretes e histórico", "Downloads, reminders and history"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Downloads)),
                I(R(FeatureFlags.Key(RolloutFeature.F6), L("Perfis e idiomas", "Profiles & languages"), L("Filtro infantil, PIN e idiomas", "Kids filter, PIN and languages"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Profile)),
                I(R(FeatureFlags.Key(RolloutFeature.F7), L("Desporto", "Sports"), L("Hub, alertas e multiview", "Hub, alerts and multiview"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Star)))));

        return groups;
    }

    private static SettingsGroupInfo Group(string slug, string title, string summary, Geometry icon, params SettingSectionInfo[] sections)
    {
        var group = new SettingsGroupInfo { Slug = slug, Title = title, Summary = summary, Icon = icon };
        foreach (var section in sections)
        {
            group.Sections.Add(section);
        }
        return group;
    }

    private static List<SettingsLeafInfo> BuildLeaves()
    {
        var leaves = new List<SettingsLeafInfo>();
        void Leaf(string slug, string title, string group, Geometry icon, params string[] rows)
        {
            var leaf = new SettingsLeafInfo { Slug = slug, Title = title, GroupTitle = group, Icon = icon };
            var section = new SettingSectionInfo { Title = L("Opções", "Options") };
            foreach (var row in rows)
            {
                var parts = row.Split('|');
                section.Rows.Add(R(slug + "_" + parts[0], parts[0], parts.Length > 1 ? parts[1] : null,
                    SettingValueKind.Opens, "", icon, null));
            }
            leaf.Sections.Add(section);
            leaves.Add(leaf);
        }
        void LeafRows(string slug, string title, string group, Geometry icon, params SettingRowInfo[] rows)
        {
            var leaf = new SettingsLeafInfo { Slug = slug, Title = title, GroupTitle = group, Icon = icon };
            var section = new SettingSectionInfo { Title = L("Opções", "Options") };
            section.Rows.AddRange(rows);
            leaf.Sections.Add(section);
            leaves.Add(leaf);
        }

        Leaf("playlists", L("Listas de reprodução", "Playlists"), L("Fontes e guia", "Sources & guide"), OwnTVIcons.Layers,
            L("Adicionar lista|Importa M3U ou portal", "Add playlist|Import M3U or portal"),
            L("Listas importadas|Gerir fontes", "Imported lists|Manage sources"),
            L("Nomes limpos|Substituir nomes", "Clean names|Replace names"),
            L("Filtro de categoria|Regex global", "Category filter|Global regex"));
        Leaf("epg-sources", L("Fontes de EPG", "EPG sources"), L("Fontes e guia", "Sources & guide"), OwnTVIcons.Guide,
            L("Atualização automática|Intervalo por fonte", "Auto refresh|Per-source interval"),
            L("Usar logótipos|Imagens do guia", "Use logos|Guide images"),
            L("Sincronizar agora|Forçar atualização", "Sync now|Force refresh"));
        // Hidden leaf: reachable only from the main window's Stalker import menu.
        Leaf("stalker", L("Portal Stalker", "Stalker portal"), L("Fontes e guia", "Sources & guide"), OwnTVIcons.LiveTv,
            L("Ligação e importação|Endereço, MAC e GUI", "Connection and import|Address, MAC and guide"));
        Leaf("source-filters", L("Filtros de catálogo", "Catalog filters"), L("Aplicação", "App"), OwnTVIcons.Folder,
            L("Categorias|Regex e visibilidade", "Categories|Regex and visibility"));
        LeafRows("tmdb-api", L("TMDB API", "TMDB API"), L("Aplicação", "App"), OwnTVIcons.Info,
            I(R("tmdbKey", L("TMDB KEY", "TMDB KEY"), L("Chave da API TMDB (opcional)", "TMDB API key (optional)"), SettingValueKind.Text, "", OwnTVIcons.Info)),
            I(R("tmdb_resync", L("Forçar re-sync", "Force re-sync"), L("Reconstrói o destaque TMDB agora", "Rebuild the TMDB showcase now"), SettingValueKind.Action, L("Sincronizar", "Sync"), OwnTVIcons.Refresh)));
        Leaf("clock", L("Relógio do overlay", "Overlay clock"), L("Aplicação", "App"), OwnTVIcons.Clock,
            L("Tamanho da fonte|18 a 56", "Font size|18 to 56"));
        Leaf("updates", L("Atualizações", "Updates"), L("Aplicação", "App"), OwnTVIcons.Refresh,
            L("Estado|Página de versões", "Status|Releases page"));
        Leaf("app-info", L("Aplicação e dados", "App & data"), L("Aplicação", "App"), OwnTVIcons.Info,
            L("Versão e caminhos|Informação local", "Version and paths|Local information"));
        Leaf("app-lock", L("Bloquear definições", "Lock settings"), L("Aplicação", "App"), OwnTVIcons.Lock,
            L("PIN|Ativar e alterar", "PIN|Enable and change"));
        Leaf("app-diagnostics", L("Diagnóstico", "Diagnostics"), L("Aplicação", "App"), OwnTVIcons.Edit,
            L("Tempos e registo|Medição e ficheiro", "Timings and log|Measurement and file"));
        Leaf("profiles", L("Perfis", "Profiles"), L("Perfil", "Profile"), OwnTVIcons.Profile,
            L("Lista|Adicionar, editar e trocar", "List|Add, edit and switch"));
        Leaf("profile-lock", L("Bloquear definições", "Lock settings"), L("Perfil", "Profile"), OwnTVIcons.Lock,
            L("PIN do perfil|Ativar e desativar", "Profile PIN|Enable and disable"));
        LeafRows("parental", L("Controlo parental", "Parental controls"), L("Perfil", "Profile"), OwnTVIcons.Lock,
            I(R("parental_profiles", L("Perfis infantis", "Kids profiles"), L("Filtrar categorias", "Filter categories"), SettingValueKind.Opens, "", OwnTVIcons.Profile, "leaf:profiles")),
            I(R("parental_lock", L("Bloquear definições", "Lock settings"), L("PIN do perfil", "Profile PIN"), SettingValueKind.Opens, "", OwnTVIcons.Lock, "leaf:profile-lock")));
        LeafRows("highlight", L("Realce de seleção", "Selection highlight"), L("Aparência", "Appearance"), OwnTVIcons.Star,
            I(R("highlight_thickness", L("Espessura", "Thickness"), L("Anel de foco", "Focus ring"), SettingValueKind.Stepper, "3", OwnTVIcons.Star)),
            I(R("highlight_color", L("Cor", "Colour"), L("Cor do anel", "Ring colour"), SettingValueKind.Segmented, L("Turquesa", "Teal"), OwnTVIcons.Palette, null,
                L("Turquesa", "Teal"), L("Azul", "Blue"), L("Violeta", "Violet"), L("Verde", "Green"), L("Âmbar", "Amber"))));
        LeafRows("glass", L("Fundo e transparência", "Background & glass"), L("Aparência", "Appearance"), OwnTVIcons.Layers,
            I(R("glass_background", L("Fundo", "Background"), L("Imagem ou cor", "Picture or colour"), SettingValueKind.Segmented, L("Simples", "Plain"), OwnTVIcons.Layers, null,
                L("Simples", "Plain"), L("Imagem", "Picture"))),
            I(R("glass_picture", L("Imagem", "Picture"), L("Ficheiro de fundo", "Background file"), SettingValueKind.Action, L("Nenhuma", "None"), OwnTVIcons.Folder)),
            I(R("glass_look", L("Aspeto", "Look"), L("Nitidez ou desfoque", "Sharp or soft"), SettingValueKind.Segmented, L("Suave", "Soft"), OwnTVIcons.Expand, null,
                L("Nitido", "Sharp"), L("Suave", "Soft"))),
            I(R("glass_darken", L("Escurecer", "Darken"), L("Escurecimento", "Dimming"), SettingValueKind.Stepper, "0%", OwnTVIcons.Palette)),
            I(R("glass_blur", L("Desfoque", "Blur"), L("Intensidade", "Intensity"), SettingValueKind.Stepper, "8", OwnTVIcons.Expand)),
            I(R("glass_opacity", L("Opacidade", "Opacity"), L("Transparência dos painéis", "Panel transparency"), SettingValueKind.Stepper, "85%", OwnTVIcons.Layers)));
        LeafRows("fonts", L("Fontes", "Fonts"), L("Aparência", "Appearance"), OwnTVIcons.Edit,
            I(R("font_size", L("Tamanho da fonte", "Font size"), L("Texto principal", "Main text"), SettingValueKind.Stepper, "13", OwnTVIcons.Edit)),
            I(R("popup_font_size", L("Tamanho da fonte popup", "Popup font size"), L("Janelas flutuantes", "Floating windows"), SettingValueKind.Stepper, "12", OwnTVIcons.Edit)),
            I(R("ui_font", L("Fonte da interface", "Main interface font"), L("Família principal", "Primary family"), SettingValueKind.Segmented, L("Jakarta", "Jakarta"), OwnTVIcons.Edit, null,
                L("Sistema", "System"), L("Jakarta", "Jakarta"), L("Segoe", "Segoe"))),
            I(R("popup_font", L("Fonte dos popups", "Popup font"), L("Família secundária", "Secondary family"), SettingValueKind.Segmented, L("Jakarta", "Jakarta"), OwnTVIcons.Edit, null,
                L("Sistema", "System"), L("Jakarta", "Jakarta"), L("Segoe", "Segoe"))));
        LeafRows("home", L("Ecrã inicial", "Home screen"), L("Layout", "Layout"), OwnTVIcons.Home,
            I(R("home_trending", L("Em destaque", "Now trending"), L("Linha principal", "Hero row"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Home)),
            I(R("home_trending_style", L("Estilo do destaque", "Trending style"), L("Cartaz ou faixa", "Banner or strip"), SettingValueKind.Segmented, L("Cartaz", "Banner"), OwnTVIcons.Aspect, null,
                L("Cartaz", "Banner"), L("Faixa", "Strip"))),
            I(R("home_hero_preview", L("Pré-visualização", "Hero preview"), L("Ao passar o cursor", "On hover"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.LiveTv)),
            I(R("home_live_row", L("Continuar a ver ao vivo", "Live keep watching"), L("Linha de canais", "Channel row"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.LiveTv)),
            I(R("home_movies_row", L("Continuar a ver filmes", "Movies keep watching"), L("Linha de filmes", "Movie row"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.PlayCircle)),
            I(R("home_series_row", L("Continuar a ver séries", "Series keep watching"), L("Linha de séries", "Series row"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Grid)));
        LeafRows("browsing", L("Listas de navegação", "Browsing lists"), L("Layout", "Layout"), OwnTVIcons.History,
            I(R("browse_last_category", L("Última categoria", "Last category"), L("Relembrar", "Remember"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.History)),
            I(R("browse_guide_follow", L("Guia segue o direto", "Guide follows live"), L("Sempre aberto", "Always open"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Guide)),
            I(R("browse_last_item", L("Último item", "Last item"), L("Relembrar", "Remember"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.History)));
        LeafRows("content-menus", L("Menus de conteúdo", "Content menus"), L("Layout", "Layout"), OwnTVIcons.More,
            I(R("menu_quick_actions", L("Ações rápidas", "Quick actions"), L("Favoritos e reprodução", "Favorite and play"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Play)),
            I(R("menu_details", L("Menu de detalhes", "Details menu"), L("Informação", "Information"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Info)));
        LeafRows("customize", L("Personalizar", "Customize"), L("Conteúdo", "Content"), OwnTVIcons.Edit,
            R("customize_hidden_movie", L("Categorias ocultas em filmes", "Hidden movie categories"), L("Escolher visíveis", "Pick visible"), SettingValueKind.Opens, "", OwnTVIcons.Edit, "leaf:customize"),
            R("customize_hidden_series", L("Categorias ocultas em séries", "Hidden series categories"), L("Escolher visíveis", "Pick visible"), SettingValueKind.Opens, "", OwnTVIcons.Edit, "leaf:customize"));
        LeafRows("metadata", L("Metadados", "Metadata"), L("Conteúdo", "Content"), OwnTVIcons.Info,
            I(R("metadata_source", L("Fonte de metadados", "Metadata source"), L("Provedor, TMDB ou desativado", "Provider, TMDB or off"), SettingValueKind.Segmented, L("Provedor", "Provider"), OwnTVIcons.Info, null,
                L("Desativado", "Off"), L("Provedor", "Provider"), "TMDB")),
            R("metadata_language", L("Idioma dos metadados", "Metadata language"), L("Idioma preferido", "Preferred language"), SettingValueKind.Choice, "en-US", OwnTVIcons.Translate, "leaf:metadata"));
        LeafRows("open-subtitles", L("OpenSubtitles", "OpenSubtitles"), L("Conteúdo", "Content"), OwnTVIcons.Subtitles,
            R("subtitle_language", L("Idioma de pesquisa", "Search language"), L("Idioma preferido", "Preferred language"), SettingValueKind.Choice, "en-US", OwnTVIcons.Translate, "leaf:open-subtitles"),
            I(R("subtitle_normalize", L("Filtro de título", "Title filter"), L("Normalizar ao procurar", "Normalise when searching"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Edit)),
            R("subtitle_local_search", L("Pesquisar legendas locais", "Search local subtitles"), L("Junto do vídeo", "Next to the video"), SettingValueKind.Action, L("Pesquisar", "Search"), OwnTVIcons.Search, "leaf:open-subtitles"));
        LeafRows("delete-subtitles", L("Apagar legendas", "Delete subtitles"), L("Conteúdo", "Content"), OwnTVIcons.Close,
            R("delete_subtitle_files", L("Legendas guardadas", "Saved subtitles"), L("Ficheiros locais", "Local files"), SettingValueKind.Action, L("Apagar", "Delete"), OwnTVIcons.Close, "leaf:delete-subtitles"));
        Leaf("playback", L("Velocidade e saltos", "Speed and skips"), L("Reprodutor", "Player"), OwnTVIcons.Play,
            L("Velocidade|Predefinição", "Speed|Default"),
            L("Saltar introduções|Ativado", "Skip intros|Enabled"),
            L("Chave TheIntroDB|Opcional", "TheIntroDB key|Optional"));
        Leaf("external-player", L("Reprodutor externo", "External player"), L("Reprodutor", "Player"), OwnTVIcons.Expand,
            L("Aplicação|Selecionar app", "Application|Pick app"),
            L("Formatos|Extensions", "Formats|Extensions"));
        Leaf("subtitle-appearance", L("Aparência das legendas", "Subtitle appearance"), L("Som e legendas", "Sound & subtitles"), OwnTVIcons.Subtitles,
            L("Tamanho|Escala", "Size|Scale"),
            L("Fonte|Família", "Font|Family"),
            L("Cor|Cor do texto", "Colour|Text colour"),
            L("Posição|Na tela", "Position|Screen anchor"),
            L("Vertical| ajuste", "Vertical|Fine adjustment"),
            L("Transparência do fundo|Caixa", "Background transparency|Box"));
        Leaf("language", L("Idioma", "Language"), L("Aplicação", "App"), OwnTVIcons.Translate,
            L("Idioma da interface|Português ou inglês", "Interface language|Portuguese or English"));
        Leaf("proxy", L("Proxy", "Proxy"), L("Aplicação", "App"), OwnTVIcons.Translate,
            L("Usar proxy|Ativar", "Use proxy|Enable"),
            L("Servidor|Endereço e porta", "Server|Address and port"));
        Leaf("dns", L("DNS", "DNS"), L("Aplicação", "App"), OwnTVIcons.Translate,
            L("Usar DNS personalizado|Ativar", "Use custom DNS|Enable"),
            L("Servidor|Endereço", "Server|Address"));
        Leaf("sports", L("Desporto", "Sports"), L("Aplicação", "App"), OwnTVIcons.Star,
            L("Ligas|Gerir", "Leagues|Manage"),
            L("Equipas|Gerir", "Teams|Manage"),
            L("Alertas|Notificações", "Alerts|Notifications"));
        Leaf("sports-leagues", L("Ligas", "Leagues"), L("Desporto", "Sports"), OwnTVIcons.Star, L("Ligas favoritas|Selecionar", "Favorite leagues|Select"));
        Leaf("sports-teams", L("Equipas", "Teams"), L("Desporto", "Sports"), OwnTVIcons.Star, L("Equipas favoritas|Selecionar", "Favorite teams|Select"));
        Leaf("sports-alerts", L("Alertas", "Alerts"), L("Desporto", "Sports"), OwnTVIcons.Bell, L("Notificações|Ativar", "Notifications|Enable"));
        Leaf("catchup-sources", L("Catch-up por lista", "Catch-up per playlist"), L("Fontes e guia", "Sources & guide"), OwnTVIcons.Layers,
            L("Fuso horário|Por lista", "Timezone|Per playlist"));
        Leaf("latency", L("Latência ao vivo", "Live latency"), L("Reprodutor", "Player"), OwnTVIcons.LiveTv,
            L("Perfil de latência|Baixa ou alta", "Latency profile|Low or high"));
        Leaf("preroll", L("Pré-roll", "Preroll"), L("Reprodutor", "Player"), OwnTVIcons.Play, L("Segmento inicial|Segundos", "Opening segment|Seconds"));
        Leaf("tune-timeout", L("Tempo de sintonização", "Tune timeout"), L("Reprodutor", "Player"), OwnTVIcons.Clock, L("Limite|Segundos", "Limit|Seconds"));
        Leaf("live-preview", L("Pré-visualização ao vivo", "Live preview"), L("Direto", "Live"), OwnTVIcons.LiveTv,
            L("Pré-visualização|Indisponível no Windows", "Preview|Unavailable on Windows"));
        Leaf("category-order", L("Ordem das categorias", "Category order"), L("Direto", "Live"), OwnTVIcons.Playlist,
            L("Ordenar categorias|Mover para cima ou para baixo", "Sort categories|Move up or down"));
        Leaf("guide-density", L("Densidade do guia", "Guide density"), L("Guia", "Guide"), OwnTVIcons.Guide,
            L("Altura da linha|Compacta a normal", "Row height|Compact to normal"));
        Leaf("keep-watching", L("Continuar a ver", "Keep watching"), L("Ver e gravar", "Watch & record"), OwnTVIcons.Home,
            L("Linhas no ecrã inicial|De 1 a 8", "Home rows|From 1 to 8"));
        Leaf("clear-history", L("Limpar histórico", "Clear history"), L("Ver e gravar", "Watch & record"), OwnTVIcons.Close,
            L("Histórico|Remove todos os registos", "History|Remove all entries"));
        Leaf("recordings", L("Gravações", "Recordings"), L("Ver e gravar", "Watch & record"), OwnTVIcons.Rec,
            L("Agendamentos|Remover da lista", "Schedules|Remove from list"));
        Leaf("schedule", L("Agendar gravação", "Schedule recording"), L("Ver e gravar", "Watch & record"), OwnTVIcons.Calendar,
            L("Programas do guia|Agendar sem captura automática", "Guide programmes|Schedule without automatic capture"));
        Leaf("storage", L("Pasta das transferências", "Download folder"), L("Ver e gravar", "Watch & record"), OwnTVIcons.Folder,
            L("Local das transferências|Só leitura", "Download location|Read only"));

        return leaves;
    }
}
