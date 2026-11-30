// Generated from OwnTV_Core core-1.0.72 SportsCatalog.kt; do not edit by hand.
namespace OwnTV.Core.Sports;

public static class SportsCatalog
{
    public const string CricketAll = "cricket/all";

    public static IReadOnlyList<League> Leagues { get; } = new[]
    {
        new League(Sport.SOCCER, "uefa.champions", "Champions League", "", null, true, new[] { "UEFA Champions League", "UCL", "Ligue des Champions", "Liga de Campeones", "Königsklasse" }, true, null),
        new League(Sport.SOCCER, "uefa.europa", "Europa League", "", null, true, new[] { "UEFA Europa League", "UEL", "Ligue Europa" }, true, null),
        new League(Sport.SOCCER, "uefa.europa.conf", "Conference League", "", null, true, new[] { "UEFA Conference League", "UECL", "Ligue Europa Conférence" }, true, null),
        new League(Sport.SOCCER, "uefa.nations", "Nations League", "", null, true, new[] { "UEFA Nations League", "Ligue des Nations" }, true, null),
        new League(Sport.SOCCER, "uefa.super_cup", "UEFA Super Cup", "", null, false, new[] { "UEFA Supercup", "Supercoupe de l'UEFA" }, true, null),
        new League(Sport.SOCCER, "uefa.wchampions", "Women's Champions League", "", null, true, new[] { "UEFA Women's Champions League", "UWCL", "Womens Champions League" }, true, null),
        new League(Sport.SOCCER, "fifa.world", "FIFA World Cup", "", null, true, new[] { "World Cup", "Coupe du Monde", "Copa Mundial", "Copa do Mundo", "Fußball-WM" }, true, null),
        new League(Sport.SOCCER, "fifa.wwc", "FIFA Women's World Cup", "", null, true, new[] { "Women's World Cup", "Womens World Cup", "Frauen-WM" }, true, null),
        new League(Sport.SOCCER, "fifa.cwc", "FIFA Club World Cup", "", null, true, new[] { "Club World Cup", "Klub-WM", "Mundial de Clubes" }, true, null),
        new League(Sport.SOCCER, "fifa.worldq.uefa", "World Cup Qualifying – UEFA", "", null, true, new[] { "World Cup Qualifiers", "WM-Qualifikation" }, true, null),
        new League(Sport.SOCCER, "fifa.worldq.conmebol", "World Cup Qualifying – CONMEBOL", "", null, true, new[] { "World Cup Qualifiers", "Eliminatorias" }, true, null),
        new League(Sport.SOCCER, "fifa.worldq.concacaf", "World Cup Qualifying – Concacaf", "", null, true, new[] { "World Cup Qualifiers" }, true, null),
        new League(Sport.SOCCER, "fifa.worldq.afc", "World Cup Qualifying – AFC", "", null, true, new[] { "World Cup Qualifiers" }, true, null),
        new League(Sport.SOCCER, "fifa.worldq.caf", "World Cup Qualifying – CAF", "", null, true, new[] { "World Cup Qualifiers" }, true, null),
        new League(Sport.SOCCER, "fifa.friendly", "International Friendlies", "", null, false, new[] { "International Friendly", "Länderspiel" }, true, null),
        new League(Sport.SOCCER, "uefa.euro", "EURO", "", null, true, new[] { "UEFA EURO", "European Championship", "Europameisterschaft", "Fußball-EM" }, true, null),
        new League(Sport.SOCCER, "uefa.weuro", "Women's EURO", "", null, true, new[] { "UEFA Women's EURO", "Womens EURO", "Frauen-EM" }, true, null),
        new League(Sport.SOCCER, "eng.1", "Premier League", "", "GB", true, new[] { "English Premier League", "EPL" }, true, null),
        new League(Sport.SOCCER, "eng.2", "Championship", "", "GB", true, new[] { "EFL Championship", "Sky Bet Championship", "English Championship" }, false, null),
        new League(Sport.SOCCER, "eng.3", "League One", "", "GB", true, new[] { "EFL League One", "Sky Bet League One" }, true, null),
        new League(Sport.SOCCER, "eng.fa", "FA Cup", "", "GB", false, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "eng.league_cup", "Carabao Cup", "", "GB", false, new[] { "EFL Cup", "League Cup" }, true, null),
        new League(Sport.SOCCER, "eng.charity", "Community Shield", "", "GB", false, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "eng.w.1", "Women's Super League", "", "GB", true, new[] { "WSL", "Womens Super League" }, true, null),
        new League(Sport.SOCCER, "sco.1", "Scottish Premiership", "", "GB", true, new[] { "SPFL Premiership", "William Hill Premiership" }, true, null),
        new League(Sport.SOCCER, "sco.tennents", "Scottish Cup", "", "GB", false, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "sco.cis", "Scottish League Cup", "", "GB", true, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "ger.1", "Bundesliga", "", "DE", true, new[] { "1. Bundesliga" }, true, null),
        new League(Sport.SOCCER, "ger.2", "2. Bundesliga", "", "DE", true, new[] { "Zweite Bundesliga" }, true, null),
        new League(Sport.SOCCER, "ger.dfb_pokal", "DFB-Pokal", "", "DE", false, new[] { "German Cup" }, true, null),
        new League(Sport.SOCCER, "esp.1", "LaLiga", "", "ES", true, new[] { "La Liga", "Primera División" }, true, null),
        new League(Sport.SOCCER, "esp.2", "LaLiga 2", "", "ES", true, new[] { "La Liga 2", "LaLiga Hypermotion", "Segunda División" }, true, null),
        new League(Sport.SOCCER, "esp.copa_del_rey", "Copa del Rey", "", "ES", false, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "esp.super_cup", "Supercopa de España", "", "ES", false, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "ita.1", "Serie A", "", "IT", true, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "ita.2", "Serie B", "", "IT", true, new[] { "Serie BKT" }, true, null),
        new League(Sport.SOCCER, "ita.coppa_italia", "Coppa Italia", "", "IT", false, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "ita.super_cup", "Supercoppa Italiana", "", "IT", false, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "fra.1", "Ligue 1", "", "FR", true, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "fra.2", "Ligue 2", "", "FR", true, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "fra.coupe_de_france", "Coupe de France", "", "FR", false, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "ned.1", "Eredivisie", "", "NL", true, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "ned.cup", "KNVB Beker", "", "NL", false, new[] { "KNVB Cup" }, true, null),
        new League(Sport.SOCCER, "por.1", "Liga Portugal", "", "PT", true, new[] { "Primeira Liga" }, true, null),
        new League(Sport.SOCCER, "por.taca.portugal", "Taça de Portugal", "", "PT", false, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "bel.1", "Pro League", "", "BE", true, new[] { "Jupiler Pro League", "Belgian Pro League" }, true, null),
        new League(Sport.SOCCER, "aut.1", "Austrian Bundesliga", "", "AT", true, new[] { "Admiral Bundesliga", "Österreichische Bundesliga" }, true, null),
        new League(Sport.SOCCER, "sui.1", "Swiss Super League", "", "CH", true, new[] { "Credit Suisse Super League" }, true, null),
        new League(Sport.SOCCER, "den.1", "Superliga", "", "DK", true, new[] { "Danish Superliga", "3F Superliga", "Superligaen" }, false, null),
        new League(Sport.SOCCER, "nor.1", "Eliteserien", "", "NO", true, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "swe.1", "Allsvenskan", "", "SE", true, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "gre.1", "Greek Super League", "", "GR", true, new[] { "Super League Greece", "Stoiximan Super League" }, true, null),
        new League(Sport.SOCCER, "tur.1", "Süper Lig", "", "TR", true, new[] { "Turkish Super Lig" }, true, null),
        new League(Sport.SOCCER, "tur.2", "1. Lig", "", "TR", true, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "ksa.1", "Saudi Pro League", "", "SA", true, new[] { "Roshn Saudi League" }, true, null),
        new League(Sport.SOCCER, "ksa.kings.cup", "King's Cup", "", "SA", false, new[] { "Kings Cup" }, true, null),
        new League(Sport.SOCCER, "afc.champions", "AFC Champions League Elite", "", null, true, new[] { "AFC Champions League", "ACL Elite" }, true, null),
        new League(Sport.SOCCER, "afc.cup", "AFC Champions League Two", "", null, true, new[] { "ACL Two" }, true, null),
        new League(Sport.SOCCER, "afc.asian.cup", "AFC Asian Cup", "", null, true, new[] { "Asian Cup" }, true, null),
        new League(Sport.SOCCER, "ind.1", "Indian Super League", "", "IN", true, new[] { "ISL" }, true, null),
        new League(Sport.SOCCER, "caf.champions", "CAF Champions League", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "caf.nations", "Africa Cup of Nations", "", null, true, new[] { "AFCON", "Coupe d'Afrique des Nations" }, true, null),
        new League(Sport.SOCCER, "usa.1", "MLS", "", "US", true, new[] { "Major League Soccer" }, true, null),
        new League(Sport.SOCCER, "usa.nwsl", "NWSL", "", "US", true, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "mex.1", "Liga MX", "", "MX", true, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "concacaf.champions", "Concacaf Champions Cup", "", null, false, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "concacaf.leagues.cup", "Leagues Cup", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "concacaf.gold", "Concacaf Gold Cup", "", null, true, new[] { "Gold Cup" }, true, null),
        new League(Sport.SOCCER, "bra.1", "Brasileirão", "", "BR", true, new[] { "Brasileirão Série A", "Campeonato Brasileiro" }, true, null),
        new League(Sport.SOCCER, "bra.copa_do_brazil", "Copa do Brasil", "", "BR", false, Array.Empty<string>(), true, null),
        new League(Sport.SOCCER, "arg.1", "Liga Profesional", "", "AR", true, new[] { "Liga Profesional Argentina" }, true, null),
        new League(Sport.SOCCER, "conmebol.libertadores", "Copa Libertadores", "", null, true, new[] { "Libertadores" }, true, null),
        new League(Sport.SOCCER, "conmebol.sudamericana", "Copa Sudamericana", "", null, true, new[] { "Sudamericana" }, true, null),
        new League(Sport.SOCCER, "conmebol.america", "Copa América", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.BASKETBALL, "nba", "NBA", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.BASKETBALL, "wnba", "WNBA", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.BASKETBALL, "mens-college-basketball", "NCAA Basketball", "NCAAM", "US", true, new[] { "College Basketball", "March Madness" }, true, 50),
        new League(Sport.BASKETBALL, "womens-college-basketball", "NCAA Women's Basketball", "NCAAW", "US", true, new[] { "Women's College Basketball" }, true, 50),
        new League(Sport.BASKETBALL, "fiba", "FIBA World Cup", "", null, true, new[] { "Basketball World Cup", "Basketball-WM" }, true, null),
        new League(Sport.TENNIS, "atp", "ATP", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.TENNIS, "wta", "WTA", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.CRICKET, "all", "Cricket", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.RACING, "f1", "Formula 1", "F1", null, true, new[] { "F1", "Formula One", "Formel 1", "Formule 1", "Fórmula 1", "Formula Uno" }, true, null),
        new League(Sport.RACING, "irl", "IndyCar", "", null, true, new[] { "Indy Car", "Indy 500" }, true, null),
        new League(Sport.RACING, "nascar-premier", "NASCAR Cup Series", "NASCAR", "US", true, new[] { "NASCAR" }, true, null),
        new League(Sport.RACING, "nascar-secondary", "NASCAR O'Reilly Auto Parts Series", "NASCAR O'Reilly", "US", true, new[] { "NASCAR O'Reilly", "NASCAR Xfinity" }, true, null),
        new League(Sport.RACING, "nascar-truck", "NASCAR Truck Series", "NASCAR Truck", "US", true, new[] { "NASCAR Craftsman Truck Series", "NASCAR Trucks" }, true, null),
        new League(Sport.HOCKEY, "nhl", "NHL", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.HOCKEY, "olympics-mens-ice-hockey", "Olympic Men's Ice Hockey", "", null, true, new[] { "Olympic Ice Hockey" }, true, null),
        new League(Sport.HOCKEY, "olympics-womens-ice-hockey", "Olympic Women's Ice Hockey", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.FOOTBALL, "nfl", "NFL", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.FOOTBALL, "college-football", "College Football", "NCAAF", "US", true, new[] { "NCAAF", "NCAA Football" }, true, 80),
        new League(Sport.MMA, "ufc", "UFC", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.MMA, "pfl", "PFL", "", null, true, new[] { "Professional Fighters League" }, true, null),
        new League(Sport.MMA, "ofc", "ONE Championship", "ONE", null, true, new[] { "ONE Fight Night" }, true, null),
        new League(Sport.BASEBALL, "mlb", "MLB", "", null, true, new[] { "Major League Baseball" }, true, null),
        new League(Sport.BASEBALL, "world-baseball-classic", "World Baseball Classic", "", null, false, Array.Empty<string>(), true, null),
        new League(Sport.GOLF, "pga", "PGA Tour", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.GOLF, "eur", "DP World Tour", "", null, true, new[] { "European Tour" }, true, null),
        new League(Sport.GOLF, "lpga", "LPGA Tour", "", null, true, new[] { "LPGA" }, true, null),
        new League(Sport.GOLF, "liv", "LIV Golf", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.RUGBY, "180659", "Six Nations", "", null, true, new[] { "6 Nations", "Tournoi des Six Nations", "Sei Nazioni" }, true, null),
        new League(Sport.RUGBY, "164205", "Rugby World Cup", "", null, true, new[] { "Coupe du Monde de Rugby", "Rugby-WM" }, true, null),
        new League(Sport.RUGBY, "244293", "The Rugby Championship", "", null, true, new[] { "Rugby Championship" }, true, null),
        new League(Sport.RUGBY, "271937", "Champions Cup", "", null, true, new[] { "European Rugby Champions Cup" }, true, null),
        new League(Sport.RUGBY, "267979", "Premiership Rugby", "", null, true, new[] { "Gallagher Premiership", "Gallagher PREM" }, true, null),
        new League(Sport.RUGBY, "270559", "Top 14", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.RUGBY, "270557", "United Rugby Championship", "", null, true, new[] { "URC" }, true, null),
        new League(Sport.RUGBY, "242041", "Super Rugby Pacific", "", null, true, new[] { "Super Rugby" }, true, null),
        new League(Sport.RUGBY, "17567", "Nations Championship", "", null, true, Array.Empty<string>(), true, null),
        new League(Sport.RUGBY, "289234", "International Test Matches", "", null, false, new[] { "Autumn Nations Series", "Summer Nations Series" }, true, null),
        new League(Sport.RUGBY, "272073", "European Challenge Cup", "", null, true, new[] { "EPCR Challenge Cup" }, true, null),
        new League(Sport.RUGBY, "268565", "British & Irish Lions Tour", "", null, false, new[] { "British and Irish Lions", "Lions Tour" }, true, null),
        new League(Sport.RUGBY, "289237", "Women's Rugby World Cup", "", null, true, new[] { "Womens Rugby World Cup" }, true, null),
        new League(Sport.RUGBY_LEAGUE, "3", "NRL", "", null, true, new[] { "National Rugby League" }, true, null),
        new League(Sport.AUSSIE_RULES, "afl", "AFL", "", null, true, new[] { "Australian Football League" }, true, null),
        new League(Sport.VOLLEYBALL, "womens-college-volleyball", "NCAA Women's Volleyball", "NCAAW", "US", true, new[] { "College Volleyball" }, true, null),
        new League(Sport.LACROSSE, "pll", "Premier Lacrosse League", "PLL", "US", true, new[] { "PLL" }, true, null),
        new League(Sport.LACROSSE, "nll", "National Lacrosse League", "NLL", null, true, new[] { "NLL" }, true, null),
    };

    private static readonly Dictionary<string, League> ByKey = Leagues.ToDictionary(
        league => league.Key, StringComparer.Ordinal);

    public static League? Find(string? key) =>
        key is null ? null : ByKey.GetValueOrDefault(key);

    public static bool IsKnownKey(string? key) => key is not null && ByKey.ContainsKey(key);

    public static IReadOnlyList<League> LeaguesOf(Sport sport) =>
        Leagues.Where(league => league.Sport == sport).ToArray();

    public static IReadOnlyList<string> CompetitionNames(Match match) =>
        (Find(match.LeagueKey)?.SearchNames ?? Array.Empty<string>())
            .Concat(new[] { match.LeagueName })
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal).ToArray();

    private static readonly IReadOnlyList<string> OtherCompetitions = new[]
    {
        "Indian Premier League", "Caribbean Premier League", "Bangladesh Premier League", "Lanka Premier League",
        "Premier League Darts", "Premier League 2", "Premier League Cup", "Premier League International Cup",
        "Basketball Champions League", "EHF Champions League", "CEV Champions League", "Volleyball Champions League",
        "World Cup of Darts", "Cricket World Cup", "T20 World Cup", "ICC World Cup", "Rugby League World Cup",
        "Ski World Cup", "FIS World Cup", "Biathlon World Cup",
        "Frauen-Bundesliga", "Handball-Bundesliga", "Basketball Bundesliga", "Volleyball Bundesliga", "Bundesliga Handball",
        "Serie A Femminile", "Serie A Women", "Brasileirão Série B", "Serie B Femminile",
        "Vrouwen Eredivisie", "Eredivisie Vrouwen", "Liga Portugal 2",
        "NBA G League", "NBA Summer League", "MLS Next Pro", "F1 Academy", "PGA Tour Champions",
        "Women's Six Nations", "U20 Six Nations", "Six Nations U20", "Copa del Rey de Baloncesto",
    };

    public static IReadOnlyList<string> AllCompetitionNames { get; } = Leagues
        .SelectMany(league => league.SearchNames)
        .Concat(OtherCompetitions)
        .Distinct(StringComparer.Ordinal).ToArray();
}
