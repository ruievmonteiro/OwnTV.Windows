using System.Windows.Media;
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
                R("profile_add", L("Adicionar perfil", "Add a profile"), L("Cria um perfil novo", "Create a new profile"), SettingValueKind.Action, L("Adicionar", "Add"), OwnTVIcons.Add),
                R("profile_one", L("Perfil principal", "Main profile"), L("Em utilização", "In use"), SettingValueKind.Tag, L("EM UTILIZAÇÃO", "IN USE"), OwnTVIcons.Profile),
                R("profile_lock", L("Bloquear definições", "Lock settings"), L("Pedir PIN ao abrir", "Ask for a PIN on open"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Lock),
                R("profile_parental", L("Controlo parental", "Parental controls"), L("Restringe categorias", "Restrict categories"), SettingValueKind.Opens, L("Desativado", "Off"), OwnTVIcons.Lock))));

        groups.Add(Group("sources", L("Fontes e guia", "Sources & guide"), L("Playlists, EPG e catch-up", "Playlists, EPG and catch-up"), OwnTVIcons.Playlist,
            S(L("Fontes", "Sources"),
                R("playlists", L("Listas de reprodução", "Playlists"), L("Importa e gere fontes", "Import and manage sources"), SettingValueKind.Opens, "0", OwnTVIcons.Layers, "leaf:playlists"),
                R("epg_sources", L("Fontes de EPG", "EPG sources"), L("Portais e guias", "Portals and guides"), SettingValueKind.Opens, "0", OwnTVIcons.Guide, "leaf:epg-sources"),
                R("stalker", L("Portal Stalker", "Stalker portal"), L("Endereço, MAC e importação", "Address, MAC and import"), SettingValueKind.Opens, L("Configurar", "Configure"), OwnTVIcons.LiveTv, "leaf:stalker")),
            S(L("Guia e catch-up", "Guide & catch-up"),
                R("epg_offset", L("Desvio horário do EPG", "EPG time offset"), L("Ajusta os horários do guia", "Shift guide times"), SettingValueKind.Opens, L("Desativado", "Off"), OwnTVIcons.Clock),
                R("reminders", L("Lembretes", "Reminders"), L("Avisos antes dos programas", "Alerts before programmes"), SettingValueKind.Opens, L("Perguntar", "Ask"), OwnTVIcons.Bell),
                R("reminder_lead", L("Antecedência do lembrete", "Reminder lead"), L("Quando avisar", "When to alert"), SettingValueKind.Opens, "10 min", OwnTVIcons.Clock),
                R("guide_days", L("Dias no guia", "Guide days"), L("Histórico mantido", "History kept"), SettingValueKind.Opens, "7", OwnTVIcons.Calendar),
                R("catchup", L("Catch-up", "Catch-up"), L("Fuso horário e reprodutor", "Timezone and player"), SettingValueKind.Opens, L("Automático", "Automatic"), OwnTVIcons.Catchup),
                R("catchup_sources", L("Catch-up por lista", "Catch-up per playlist"), L("Substituições por fonte", "Per-source overrides"), SettingValueKind.Opens, L("Desativado", "Off"), OwnTVIcons.Layers))));

        groups.Add(Group("appearance", L("Aparência", "Appearance"), L("Tema, cores e transições", "Theme, colours and transitions"), OwnTVIcons.Palette,
            S(null,
                R("theme", L("Tema", "Theme"), L("Escuro, claro ou sistema", "Dark, light or system"), SettingValueKind.Segmented, L("Escuro", "Dark"), OwnTVIcons.Palette, null,
                    L("Sistema", "System"), L("Escuro", "Dark"), L("Claro", "Light")),
                R("accent", L("Cor de destaque", "Accent colour"), L("Cor dos controlos ativos", "Colour of active controls"), SettingValueKind.Choice, L("Turquesa", "Teal"), OwnTVIcons.Palette),
                R("focus_highlight", L("Realce de seleção", "Selection highlight"), L("Cor e espessura do anel", "Ring colour and width"), SettingValueKind.Opens, L("Normal", "Normal"), OwnTVIcons.Star, "leaf:highlight"),
                R("glass", L("Fundo e transparência", "Background & glass"), L("Imagem, desfoque e opacidade", "Picture, blur and opacity"), SettingValueKind.Opens, L("Simples · 0%", "Plain · 0%"), OwnTVIcons.Layers, "leaf:glass"),
                R("fonts", L("Fontes", "Fonts"), L("Tamanho e família", "Size and family"), SettingValueKind.Opens, L("Sistema · 100%", "System · 100%"), OwnTVIcons.Edit, "leaf:fonts"),
                R("popup_size", L("Tamanho dos popups", "Popup size"), L("Escala das janelas flutuantes", "Floating window scale"), SettingValueKind.Stepper, "100%", OwnTVIcons.Expand),
                I(R("ui_scale", L("Escala da interface", "UI scale"), L("Ajusta toda a interface", "Scales the whole interface"), SettingValueKind.Stepper, "100%", OwnTVIcons.Expand)),
                R("ambient_glow", L("Brilho ambiente", "Ambient glow"), L("Luz suave atrás dos painéis", "Soft light behind panels"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Star),
                R("animations", L("Animações", "Animations"), L("Transições da interface", "Interface transitions"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Refresh))));

        groups.Add(Group("layout", L("Layout", "Layout"), L("Navegação, Início e listas", "Navigation, Home and lists"), OwnTVIcons.Grid,
            S(null,
                R("navigation", L("Navegação", "Navigation"), L("Etiquetas e menu", "Labels and menu"), SettingValueKind.Choice, L("Etiquetas · dinâmico", "Labels · dynamic"), OwnTVIcons.More),
                R("live_opens_in", L("Ao vivo abre em", "Live opens in"), L("Vista de lista ou guia", "List or guide view"), SettingValueKind.Segmented, L("Lista", "List"), OwnTVIcons.LiveTv, null, L("Lista", "List"), L("Guia", "Guide")),
                R("vod_view", L("Vista de filmes e séries", "VOD view"), L("Grelha ou lista", "Grid or list"), SettingValueKind.Segmented, L("Grelha", "Grid"), OwnTVIcons.Grid, null, L("Lista", "List"), L("Grelha", "Grid")),
                R("home", L("Ecrã inicial", "Home screen"), L("Linhas visíveis e ordem", "Visible rows and order"), SettingValueKind.Opens, "4", OwnTVIcons.Home, "leaf:home"),
                R("browsing", L("Listas de navegação", "Browsing lists"), L("Lembrar categoria e item", "Remember category and item"), SettingValueKind.Opens, L("Categorias", "Categories"), OwnTVIcons.History, "leaf:browsing"),
                R("content_menus", L("Menus de conteúdo", "Content menus"), L("Ações nos cartões", "Actions on cards"), SettingValueKind.Opens, "", OwnTVIcons.More, "leaf:content-menus"),
                R("guide_size", L("Tamanho do guia", "Guide size"), L("Densidade das linhas", "Row density"), SettingValueKind.Stepper, "100%", OwnTVIcons.Guide))));

        groups.Add(Group("content", L("Conteúdo", "Content"), L("Metadados e legendas", "Metadata and subtitles"), OwnTVIcons.Folder,
            S(null,
                R("customize", L("Personalizar", "Customize"), L("Categorias e itens ocultos", "Hidden categories and items"), SettingValueKind.Opens, "", OwnTVIcons.Edit, "leaf:customize"),
                R("metadata", L("Metadados", "Metadata"), L("Fonte e idioma", "Source and language"), SettingValueKind.Opens, L("Desativado", "Off"), OwnTVIcons.Info, "leaf:metadata"),
                R("open_subtitles", L("OpenSubtitles", "OpenSubtitles"), L("Pesquisa e sessão", "Search and sign-in"), SettingValueKind.Opens, L("Sessão encerrada", "Signed out"), OwnTVIcons.Subtitles, "leaf:open-subtitles"),
                R("delete_subtitles", L("Apagar legendas", "Delete subtitles"), L("Remove ficheiros descarregados", "Remove downloaded files"), SettingValueKind.Action, L("Apagar", "Delete"), OwnTVIcons.Close, "leaf:delete-subtitles"))));

        groups.Add(Group("player", L("Reprodutor", "Player"), L("Vídeo, áudio e controlos", "Video, audio and controls"), OwnTVIcons.PlayCircle,
            S(L("Reprodução", "Playback"),
                R("autoplay", L("Reprodução automática", "Autoplay"), L("Segue o próximo episódio", "Play the next episode"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Play),
                R("resume", L("Retomar", "Resume"), L("Continuar onde ficou", "Continue where you left off"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.History),
                R("pause_seek", L("Pausa ao procurar", "Pause on seek"), L("Durante a procura", "While scrubbing"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Pause),
                R("latency", L("Latência ao vivo", "Live latency"), L("Atraso do fluxo", "Stream delay"), SettingValueKind.Opens, L("Baixa", "Low"), OwnTVIcons.LiveTv, "leaf:latency"),
                R("external_player", L("Reprodutor externo", "External player"), L("Aplicação para certos formatos", "App for certain formats"), SettingValueKind.Opens, L("Desativado", "Off"), OwnTVIcons.Expand, "leaf:external-player")),
            S(L("Controlos", "Controls"),
                R("gestures", L("Gestos", "Gestures"), L("Volume e brilho por gesto", "Volume and brightness gestures"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Tune),
                R("seek_step", L("Passo de procura", "Seek step"), L("Segundos por toque", "Seconds per tap"), SettingValueKind.Stepper, "10 s", OwnTVIcons.Forward),
                R("volume_step", L("Passo de volume", "Volume step"), L("Incremento de volume", "Volume increment"), SettingValueKind.Stepper, "5", OwnTVIcons.VolumeHigh),
                R("persist_choices", L("Escolhas guardadas", "Saved choices"), L("Faixas por conteúdo", "Tracks per item"), SettingValueKind.Saved, L("Nada guardado", "None saved"), OwnTVIcons.Settings))));

        groups.Add(Group("picture", L("Imagem", "Picture"), L("Escala, HDR e aspeto", "Scaling, HDR and aspect"), OwnTVIcons.Expand,
            S(L("Imagem", "Picture"),
                R("aspect", L("Modo de aspeto", "Aspect mode"), L("Ajustar ou preencher", "Fit or fill"), SettingValueKind.Opens, L("Automático", "Automatic"), OwnTVIcons.Aspect),
                R("zoom", L("Zoom", "Zoom"), L("Ampliação do vídeo", "Video magnification"), SettingValueKind.Stepper, "100%", OwnTVIcons.Expand),
                R("hdr", L("HDR", "HDR"), L("Preferir SDR", "Prefer SDR"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Palette),
                R("fps", L("Taxa de fotogramas", "Frame rate"), L("Limite de reprodução", "Playback limit"), SettingValueKind.Opens, L("Automático", "Automatic"), OwnTVIcons.Refresh),
                R("brightness", L("Brilho", "Brightness"), L("Ajuste de saída", "Output adjustment"), SettingValueKind.Stepper, "50%", OwnTVIcons.Palette))));

        groups.Add(Group("sound", L("Som e legendas", "Sound & subtitles"), L("Áudio, legendas e aparência", "Audio, subtitles and appearance"), OwnTVIcons.Headphones,
            S(L("Áudio", "Audio"),
                R("audio_track", L("Faixa de áudio", "Audio track"), L("Idioma preferido", "Preferred language"), SettingValueKind.Opens, L("Predefinição", "Default"), OwnTVIcons.Audio),
                R("passthrough", L("Passagem direta", "Passthrough"), L("Áudio digital não processado", "Unprocessed digital audio"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Audio),
                R("volume_boost", L("Reforço de volume", "Volume boost"), L("Ampliar áudio baixo", "Amplify quiet audio"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.VolumeHigh)),
            S(L("Legendas", "Subtitles"),
                R("subtitle_track", L("Faixa de legendas", "Subtitle track"), L("Idioma preferido", "Preferred language"), SettingValueKind.Opens, L("Desativado", "Off"), OwnTVIcons.Subtitles),
                R("subtitle_appearance", L("Aparência das legendas", "Subtitle appearance"), L("Tamanho, cor e posição", "Size, colour and position"), SettingValueKind.Opens, "100%", OwnTVIcons.Subtitles, "leaf:subtitle-appearance"),
                R("subtitle_search", L("Pesquisar legendas", "Search subtitles"), L("OpenSubtitles", "OpenSubtitles"), SettingValueKind.Opens, L("Pesquisar", "Search"), OwnTVIcons.Search),
                R("delete_subtitles_row", L("Apagar legendas", "Delete subtitles"), L("Ficheiros descarregados", "Downloaded files"), SettingValueKind.Action, L("Apagar", "Delete"), OwnTVIcons.Close, "leaf:delete-subtitles"))));

        groups.Add(Group("live", L("TV ao vivo", "Live TV"), L("Canais, guia e gravações", "Channels, guide and recordings"), OwnTVIcons.LiveTv,
            S(L("Canais", "Channels"),
                R("channel_numbers", L("Números de canal", "Channel numbers"), L("Mostrar no ecrã", "Show on screen"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.LiveTv),
                R("channel_logos", L("Logótipos dos canais", "Channel logos"), L("Imagens no guia", "Images in the guide"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Playlist),
                R("live_preview", L("Pré-visualização ao vivo", "Live preview"), L("Miniatura no guia", "Thumbnail in the guide"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.LiveTv),
                R("preview_sound", L("Som da pré-visualização", "Preview sound"), L("Áudio na miniatura", "Audio in the thumbnail"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.VolumeLow),
                R("category_order", L("Ordem das categorias", "Category order"), L("Organizar canais", "Organise channels"), SettingValueKind.Opens, "", OwnTVIcons.Playlist)),
            S(L("Guia", "Guide"),
                R("guide_density", L("Densidade do guia", "Guide density"), L("Tamanho das linhas", "Row size"), SettingValueKind.Stepper, "100%", OwnTVIcons.Guide),
                R("guide_follow_live", L("Seguir o direto", "Follow live"), L("Manter o programa atual", "Keep the current programme"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.LiveTv),
                R("guide_catchup", L("Programas passados", "Past programmes"), L("Abrir do início", "Open from the start"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Catchup))));

        groups.Add(Group("watching", L("Ver e gravar", "Watching & recording"), L("Histórico, gravações e lembretes", "History, recordings and reminders"), OwnTVIcons.Rec,
            S(L("Histórico", "History"),
                R("watch_history", L("Histórico de visualização", "Watch history"), L("Guardar o que viste", "Remember what you watched"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.History),
                R("keep_watching", L("Continuar a ver", "Keep watching"), L("Linhas no ecrã inicial", "Rows on the home screen"), SettingValueKind.Opens, "3", OwnTVIcons.Home, "leaf:home"),
                R("clear_history", L("Limpar histórico", "Clear history"), L("Remove todos os registos", "Remove all entries"), SettingValueKind.Action, L("Limpar", "Clear"), OwnTVIcons.Close)),
            S(L("Gravações", "Recordings"),
                R("recordings", L("Gravações", "Recordings"), L("Programas gravados", "Recorded programmes"), SettingValueKind.Opens, "0", OwnTVIcons.Rec),
                R("schedule", L("Agendar gravação", "Schedule recording"), L("A partir do guia", "From the guide"), SettingValueKind.Opens, "", OwnTVIcons.Calendar),
                R("storage", L("Pasta das transferências", "Download folder"), L("Onde guardar vídeos", "Where videos are saved"), SettingValueKind.Opens, "", OwnTVIcons.Folder, "leaf:app-info"),
                R("wifi_only", L("Transferir só por Wi-Fi", "Download over Wi-Fi only"), L("Evitar dados móveis", "Avoid mobile data"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Downloads))));

        groups.Add(Group("app", L("Aplicação", "App"), L("Idioma, rede e atualizações", "Language, network and updates"), OwnTVIcons.Info,
            S(L("Aplicação", "Application"),
                R("sports", L("Desporto", "Sports"), L("Ligas, equipas e alertas", "Leagues, teams and alerts"), SettingValueKind.Opens, "", OwnTVIcons.Star, "leaf:sports"),
                I(R("language", L("Idioma", "Language"), L("Idioma da interface", "Interface language"), SettingValueKind.Choice,
                    TranslationSource.Instance.Get("Settings.App.LanguagePortuguese"), OwnTVIcons.Translate, null,
                    TranslationSource.Instance.Get("Settings.App.LanguagePortuguese"),
                    TranslationSource.Instance.Get("Settings.App.LanguageEnglish"))),
                I(R("clock", L("Relógio do overlay", "Overlay clock"), L("Mostrar relógio digital", "Show a digital clock"), SettingValueKind.Switch, OnOff(true), OwnTVIcons.Clock)),
                R("clock_size", L("Tamanho do relógio", "Clock size"), L("Fonte do relógio no overlay", "Overlay clock font"), SettingValueKind.Opens, "36", OwnTVIcons.Edit, "leaf:clock"),
                I(R("sync", L("Sincronização local", "Local sync"), L("Transferências entre dispositivos", "Transfers between devices"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Refresh)),
                R("settings_lock", L("Bloquear definições", "Lock settings"), L("Proteger com PIN", "Protect with a PIN"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Lock),
                R("updates", L("Atualizações", "Updates"), L("Verificar e instalar", "Check and install"), SettingValueKind.Opens, "", OwnTVIcons.Refresh, "leaf:updates")),
            S(L("Rede", "Network"),
                R("proxy", L("Proxy", "Proxy"), L("Servidor HTTP", "HTTP server"), SettingValueKind.Opens, L("Desativado", "Off"), OwnTVIcons.Translate, "leaf:proxy"),
                R("dns", L("DNS", "DNS"), L("DNS sobre HTTPS", "DNS over HTTPS"), SettingValueKind.Opens, L("Desativado", "Off"), OwnTVIcons.Translate, "leaf:dns")),
            S(L("Diagnóstico", "Diagnostics"),
                R("measured_stats", L("Estatísticas medidas", "Measured stats"), L("Tempos de reprodução", "Playback timings"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Tune),
                R("logging", L("Registo detalhado", "Detailed logging"), L("Logs de reprodução", "Playback logs"), SettingValueKind.Switch, OnOff(false), OwnTVIcons.Edit)),
            S(L("Avançado", "Advanced"),
                R("advanced_sources", L("Filtros de catálogo", "Catalog filters"), L("Regex e categorias ocultas", "Regex and hidden categories"), SettingValueKind.Opens, "", OwnTVIcons.Folder, "leaf:source-filters"),
                R("advanced_app", L("Aplicação e dados", "App & data"), L("Versão e caminhos", "Version and paths"), SettingValueKind.Opens, "", OwnTVIcons.Info, "leaf:app-info"))));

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

        Leaf("playlists", L("Listas de reprodução", "Playlists"), L("Fontes e guia", "Sources & guide"), OwnTVIcons.Layers,
            L("Adicionar lista|Importa M3U ou portal", "Add playlist|Import M3U or portal"),
            L("Listas importadas|Gerir fontes", "Imported lists|Manage sources"),
            L("Nomes limpos|Substituir nomes", "Clean names|Replace names"),
            L("Filtro de categoria|Regex global", "Category filter|Global regex"));
        Leaf("epg-sources", L("Fontes de EPG", "EPG sources"), L("Fontes e guia", "Sources & guide"), OwnTVIcons.Guide,
            L("Atualização automática|Intervalo por fonte", "Auto refresh|Per-source interval"),
            L("Usar logótipos|Imagens do guia", "Use logos|Guide images"),
            L("Sincronizar agora|Forçar atualização", "Sync now|Force refresh"));
        Leaf("stalker", L("Portal Stalker", "Stalker portal"), L("Fontes e guia", "Sources & guide"), OwnTVIcons.LiveTv,
            L("Ligação e importação|Endereço, MAC e GUI", "Connection and import|Address, MAC and guide"));
        Leaf("source-filters", L("Filtros de catálogo", "Catalog filters"), L("Aplicação", "App"), OwnTVIcons.Folder,
            L("Categorias|Regex e visibilidade", "Categories|Regex and visibility"));
        Leaf("clock", L("Relógio do overlay", "Overlay clock"), L("Aplicação", "App"), OwnTVIcons.Clock,
            L("Tamanho da fonte|18 a 56", "Font size|18 to 56"));
        Leaf("updates", L("Atualizações", "Updates"), L("Aplicação", "App"), OwnTVIcons.Refresh,
            L("Estado|Página de versões", "Status|Releases page"));
        Leaf("app-info", L("Aplicação e dados", "App & data"), L("Aplicação", "App"), OwnTVIcons.Info,
            L("Versão e caminhos|Informação local", "Version and paths|Local information"));
        Leaf("highlight", L("Realce de seleção", "Selection highlight"), L("Aparência", "Appearance"), OwnTVIcons.Star,
            L("Espessura|Anel de foco", "Thickness|Focus ring"),
            L("Cor|Cor do anel", "Colour|Ring colour"));
        Leaf("glass", L("Fundo e transparência", "Background & glass"), L("Aparência", "Appearance"), OwnTVIcons.Layers,
            L("Fundo|Imagem ou cor", "Background|Picture or colour"),
            L("Imagem|Ficheiro de fundo", "Picture|Background file"),
            L("Aspeto|Nitidez ou desfoque", "Look|Sharp or soft"),
            L("Escurecer|Escurecimento", "Darken|Dimming"),
            L("Desfoque|Intensidade", "Blur|Intensity"),
            L("Opacidade|Transparência dos painéis", "Opacity|Panel transparency"));
        Leaf("fonts", L("Fontes", "Fonts"), L("Aparência", "Appearance"), OwnTVIcons.Edit,
            L("Tamanho da fonte|Texto principal", "Font size|Main text"),
            L("Tamanho da fonte popup|Janelas flutuantes", "Popup font size|Floating windows"),
            L("Fonte da interface|Família principal", "Main interface font|Primary family"),
            L("Fonte dos popups|Família secundária", "Popup font|Secondary family"));
        Leaf("home", L("Ecrã inicial", "Home screen"), L("Layout", "Layout"), OwnTVIcons.Home,
            L("Em destaque|Linha principal", "Now trending|Hero row"),
            L("Estilo do destaque|Cartaz ou faixa", "Trending style|Banner or strip"),
            L("Pré-visualização|Ao passar o cursor", "Hero preview|On hover"),
            L("Continuar a ver ao vivo|Linha de canais", "Live keep watching|Channel row"),
            L("Continuar a ver filmes|Linha de filmes", "Movies keep watching|Movie row"),
            L("Continuar a ver séries|Linha de séries", "Series keep watching|Series row"));
        Leaf("browsing", L("Listas de navegação", "Browsing lists"), L("Layout", "Layout"), OwnTVIcons.History,
            L("Última categoria|Relembrar", "Last category|Remember"),
            L("Guia segue o direto|Sempre aberto", "Guide follows live|Always open"),
            L("Último item|Relembrar", "Last item|Remember"));
        Leaf("content-menus", L("Menus de conteúdo", "Content menus"), L("Layout", "Layout"), OwnTVIcons.More,
            L("Ações rápidas|Favoritos e reprodução", "Quick actions|Favorite and play"),
            L("Menu de detalhes|Informação", "Details menu|Information"));
        Leaf("customize", L("Personalizar", "Customize"), L("Conteúdo", "Content"), OwnTVIcons.Edit,
            L("Categorias ocultas|Por tipo", "Hidden categories|Per type"),
            L("Itens ocultos|Por tipo", "Hidden items|Per type"));
        Leaf("metadata", L("Metadados", "Metadata"), L("Conteúdo", "Content"), OwnTVIcons.Info,
            L("Fonte de metadados|Provedor ou TMDB", "Metadata source|Provider or TMDB"),
            L("Idioma dos metadados|Idioma preferido", "Metadata language|Preferred language"));
        Leaf("open-subtitles", L("OpenSubtitles", "OpenSubtitles"), L("Conteúdo", "Content"), OwnTVIcons.Subtitles,
            L("Idioma de pesquisa|Preferido", "Search language|Preferred"),
            L("Filtro de título|Normalizar", "Title filter|Normalise"),
            L("Sessão|Iniciar sessão", "Sign in|Start a session"));
        Leaf("delete-subtitles", L("Apagar legendas", "Delete subtitles"), L("Conteúdo", "Content"), OwnTVIcons.Close,
            L("Legendas guardadas|Ficheiros locais", "Saved subtitles|Local files"),
            L("Apagar tudo|Confirmação", "Delete all|Confirmation"));
        Leaf("external-player", L("Reprodutor externo", "External player"), L("Reprodutor", "Player"), OwnTVIcons.Expand,
            L("Aplicação|Selecionar app", "Application|Pick app"),
            L("Formatos|Extensions", "Formats|Extensions"));
        Leaf("subtitle-appearance", L("Aparência das legendas", "Subtitle appearance"), L("Som e legendas", "Sound & subtitles"), OwnTVIcons.Subtitles,
            L("Tamanho|Escala", "Size|Scale"),
            L("Fonte|Família", "Font|Family"),
            L("Cor|Cor do texto", "Colour|Text colour"),
            L("Posição|Vertical", "Position|Vertical"),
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

        return leaves;
    }
}
