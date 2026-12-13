namespace AutoZapret.Core;

public static class BuiltInServiceCatalog
{
    private const string DiscordImageSample = "/stickers/781323157239103548.png";

    public static IReadOnlyList<ServiceProfile> Create() =>
    [
        Profile("discord", "Discord", "Связь", true, true,
            ["discord.com", "discord.gg", "discordapp.com", "discordapp.net", "discord.media", "discordcdn.com"],
            Http("web", "discord.com", "/api/v10/gateway"), Tls("gateway", "gateway.discord.gg"), Http("cdn", "cdn.discordapp.com", DiscordImageSample) with { ExpectedContentType = "image/png" }, Stun("voice-stun", "stun.discord.com", 3478, false)),

        Profile("discord-media", "Изображения Discord", "Связь", false, false,
            ["cdn.discordapp.com", "media.discordapp.net"],
            Http("cdn-image", "cdn.discordapp.com", DiscordImageSample) with
            {
                ExpectedStatusCodes = [200],
                ExpectedContentType = "image/png"
            },
            Http("media-image", "media.discordapp.net", DiscordImageSample) with
            {
                ExpectedStatusCodes = [200],
                ExpectedContentType = "image/png"
            }) with { RequiredSuccessCount = 2, RequiredForBenchmark = true },

        Profile("youtube", "YouTube", "Видео", true, true,
            ["youtube.com", "youtu.be", "ytimg.com", "googlevideo.com", "youtubei.googleapis.com", "ggpht.com"],
            Http("web", "www.youtube.com", "/generate_204"), Http("images", "i.ytimg.com", "/generate_204", false), Tls("video", "redirector.googlevideo.com"), Quic("http3", "www.youtube.com", false)),

        Profile("twitch", "Twitch", "Видео", false, false,
            ["twitch.tv", "ttvnw.net", "jtvnw.net", "live-video.net"],
            Http("web", "www.twitch.tv"), Tls("usher", "usher.ttvnw.net")),

        Profile("telegram-web", "Telegram Web", "Связь", false, false,
            ["telegram.org", "web.telegram.org", "t.me", "telegram.me", "telegra.ph", "telegram-cdn.org"],
            Http("web", "web.telegram.org"), Tls("site", "telegram.org")),

        Profile("github", "GitHub", "Разработка", false, false,
            ["github.com", "api.github.com", "githubusercontent.com", "githubassets.com", "objects.githubusercontent.com"],
            Http("web", "github.com"), Http("api", "api.github.com", "/rate_limit"), Tls("raw", "raw.githubusercontent.com")),

        Profile("steam", "Steam", "Игровые платформы", false, false,
            ["steampowered.com", "steamcommunity.com", "steamstatic.com", "steamcontent.com", "steamserver.net"],
            Http("store", "store.steampowered.com"), Http("community", "steamcommunity.com"), Tls("api", "api.steampowered.com")),

        Profile("epic", "Epic Games / EOS", "Игровые платформы", false, false,
            ["epicgames.com", "epicgames.dev", "unrealengine.com", "ol.epicgames.com"],
            Http("store", "store.epicgames.com"), Http("status", "status.epicgames.com", "/api/v2/status.json"), Tls("eos", "api.epicgames.dev")),

        Profile("xbox-live", "Xbox Live", "Игровые платформы", false, false,
            ["xbox.com", "xboxlive.com", "xboxservices.com"],
            Http("web", "www.xbox.com"), Tls("auth", "xsts.auth.xboxlive.com")),

        Profile("playstation-network", "PlayStation Network", "Игровые платформы", false, false,
            ["playstation.com", "playstation.net", "sonyentertainmentnetwork.com"],
            Http("store", "store.playstation.com"), Http("status", "status.playstation.com")),

        Profile("battle-net", "Battle.net", "Игровые платформы", false, false,
            ["battle.net", "blizzard.com", "blzstatic.com", "blizzardusercontent.com"],
            Http("web", "battle.net"), Tls("auth", "account.battle.net")),

        Profile("ea", "EA", "Игровые платформы", false, false,
            ["ea.com", "eacdn.com", "eaassets-a.akamaihd.net"],
            Http("web", "www.ea.com"), Tls("accounts", "accounts.ea.com")),

        Profile("ubisoft-connect", "Ubisoft Connect", "Игровые платформы", false, false,
            ["ubisoft.com", "ubi.com", "ubisoftconnect.com", "ubiservices.ubi.com"],
            Http("web", "www.ubisoft.com"), Tls("services", "public-ubiservices.ubi.com")),

        Profile("riot", "Riot Games", "Игровые платформы", false, false,
            ["riotgames.com", "riotcdn.net", "riotgamescdn.com"],
            Http("web", "www.riotgames.com"), Tls("auth", "auth.riotgames.com")),

        Profile("rockstar", "Rockstar Games", "Игровые платформы", false, false,
            ["rockstargames.com", "rockstargamescdn.com", "socialclub.rockstargames.com"],
            Http("web", "www.rockstargames.com"), Tls("signin", "signin.rockstargames.com")),

        DbdProfile(),

        Profile("fortnite", "Fortnite", "Игры", false, false,
            ["fortnite.com", "ol.epicgames.com", "epicgames.com"],
            Http("site", "www.fortnite.com"), Tls("backend", "fortnite-public-service-prod11.ol.epicgames.com")),

        Profile("pubg", "PUBG", "Игры", false, false,
            ["pubg.com", "pubgapi.com", "playbattlegrounds.com"],
            Http("site", "pubg.com"), Tls("api", "api.pubg.com")),

        Profile("call-of-duty", "Call of Duty / Warzone", "Игры", false, false,
            ["callofduty.com", "activision.com", "demonware.net"],
            Http("site", "www.callofduty.com"), Tls("profile", "profile.callofduty.com")),

        Profile("apex-legends", "Apex Legends", "Игры", false, false,
            ["ea.com", "respawn.com", "eacdn.com"],
            Http("site", "www.ea.com", "/games/apex-legends"), Tls("accounts", "accounts.ea.com")),

        Profile("destiny-2", "Destiny 2", "Игры", false, false,
            ["bungie.net", "bungie.org", "destinythegame.com"],
            Http("platform", "www.bungie.net", "/Platform/Settings/"), Tls("content", "www.bungie.net")),

        Profile("warframe", "Warframe", "Игры", false, false,
            ["warframe.com", "digitalextremes.com", "warframestat.us"],
            Http("site", "www.warframe.com"), Tls("content", "content.warframe.com")),

        Profile("roblox", "Roblox", "Игры", false, false,
            ["roblox.com", "rbxcdn.com", "robloxapi.com"],
            Http("site", "www.roblox.com"), Tls("games", "games.roblox.com")),

        Profile("minecraft", "Minecraft", "Игры", false, false,
            ["minecraft.net", "minecraftservices.com", "mojang.com"],
            Tls("services", "api.minecraftservices.com"), Tls("session", "sessionserver.mojang.com")),

        Profile("valorant", "Valorant", "Игры", false, false,
            ["playvalorant.com", "riotgames.com", "riotcdn.net"],
            Http("site", "playvalorant.com"), Tls("auth", "auth.riotgames.com")),

        Profile("league-of-legends", "League of Legends", "Игры", false, false,
            ["leagueoflegends.com", "riotgames.com", "riotcdn.net"],
            Http("site", "www.leagueoflegends.com"), Tls("auth", "auth.riotgames.com"))
    ];

    private static ServiceProfile Profile(
        string id,
        string name,
        string category,
        bool enabled,
        bool critical,
        string[] domains,
        params ProbeDefinition[] probes) => new()
        {
            Id = id,
            DisplayName = name,
            Category = category,
            IsEnabledForBypass = enabled,
            IsEnabledForTests = enabled,
            IsCritical = critical,
            Rules = new ServiceRuleSet
            {
                Domains = [.. domains],
                TcpPorts = [80, 443],
                UdpPorts = [443]
            },
            Probes = [.. probes]
        };

    private static ServiceProfile DbdProfile()
    {
        var profile = Profile(
            DbdServerFixCatalog.ServiceId,
            "Dead by Daylight",
            "Игры",
            true,
            false,
            ["deadbydaylight.com", "bhvr.com", "bhvrdbd.com"],
            Http("site", "deadbydaylight.com"),
            Tls("steam-backend", "steam.live.bhvrdbd.com"),
            Tls("egs-backend", "egs.live.bhvrdbd.com", false),
            HttpOk("eac-primary-cdn", "download.eac-cdn.com"),
            HttpOk("eac-alternate-cdn", "download-alt.easyanticheat.net", false),
            Tls("eac-modules-cdn", "modules-cdn.eac-prod.on.epicgames.com"),
            Tls("eac-eos-api", "api.epicgames.dev", false));

        return profile with
        {
            Probes =
            [
                .. profile.Probes,
                .. DbdServerFixCatalog.GameLiftRegionalHosts.Select(host =>
                    UdpEcho(
                        $"gamelift-{host["gamelift-ping.".Length..^".api.aws".Length]}",
                        host,
                        DbdServerFixCatalog.GameLiftPingPort,
                        false))
            ]
        };
    }

    private static ProbeDefinition Http(string id, string host, string path = "/", bool required = true) => new()
    {
        Id = id,
        Type = ProbeType.Http,
        Host = host,
        Port = 443,
        Path = path,
        TimeoutMilliseconds = 5_000,
        Required = required
    };

    private static ProbeDefinition HttpOk(string id, string host, bool required = true) => new()
    {
        Id = id,
        Type = ProbeType.Http,
        Host = host,
        Port = 443,
        Path = "/",
        ExpectedStatusCodes = [200],
        TimeoutMilliseconds = 5_000,
        Required = required
    };

    private static ProbeDefinition Tls(string id, string host, bool required = true) => new()
    {
        Id = id,
        Type = ProbeType.Tls,
        Host = host,
        Port = 443,
        Sni = host,
        TimeoutMilliseconds = 5_000,
        Required = required
    };

    private static ProbeDefinition Stun(string id, string host, int port, bool required = true) => new()
    {
        Id = id,
        Type = ProbeType.Stun,
        Host = host,
        Port = port,
        TimeoutMilliseconds = 4_000,
        Required = required
    };

    private static ProbeDefinition UdpEcho(string id, string host, int port, bool required = true) => new()
    {
        Id = id,
        Type = ProbeType.UdpEcho,
        Host = host,
        Port = port,
        TimeoutMilliseconds = 3_000,
        Required = required
    };

    private static ProbeDefinition Quic(string id, string host, bool required = true) => new()
    {
        Id = id,
        Type = ProbeType.Quic,
        Host = host,
        Port = 443,
        Sni = host,
        TimeoutMilliseconds = 5_000,
        Required = required
    };
}
