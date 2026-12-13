namespace AutoZapret.Core;

public static class DbdServerFixCatalog
{
    public const string ServiceId = "dead-by-daylight";
    public const string EacControlPlaneOverlayFileName = "dbd-eac-control-plane.txt";
    public const int GameLiftPingPort = 7770;

    // Kept in the same order as the Flowseal discussion so generated overlays
    // remain easy to compare with the published workaround.
    public static IReadOnlyList<string> ExcludedDomains { get; } =
    [
        "steamcommunity.com",
        "steampowered.com",
        "steam-api.com",
        "valve.net",
        "steamcontent.com",
        "steamstatic.com",
        "api.steampowered.com",
        "bhvrdbd.com",
        "api.bhvrdbd.com",
        "latest.live.dbd.bhvronline.com",
        "cdn.live.dbd.bhvronline.com",
        "steam.live.bhvronline.com",
        "uploads.bhvrdbd.com",
        "api.epicgames.dev",
        "api.epicgames.com",
        "epicgames.dev",
        "ol.epicgames.com",
        "easy.ac",
        "eac.com",
        "anticheat.online",
        "module.eac.com",
        "modules-cdn.eac-prod.on.epicgames.com",
        "download-alt.easyanticheat.net",
        "download.eac-cdn.com",
        "cdn.bhvrdbd.com",
        "dbd.bhvronline.com",
        "dbd.live.bhvrdbd.com",
        "steam.live.bhvrdbd.com",
        "epic.live.bhvrdbd.com",
        "ps4.live.bhvrdbd.com",
        "ps5.live.bhvrdbd.com",
        "switch.live.bhvrdbd.com",
        "xsx.live.bhvrdbd.com",
        "patchnote.bhvrdbd.com",
        "bhvronline.com",
        "bhvr.com",
        "easyanticheat.com"
    ];

    // These endpoints are kept out of all WinDivert transformations. During the
    // prepared DBD session the app also pauses its own engine before EAC starts.
    public static IReadOnlyList<string> EacControlPlaneDomains { get; } =
    [
        "api.epicgames.dev",
        "api.epicgames.com",
        "epicgames.dev",
        "ol.epicgames.com",
        "easy.ac",
        "eac.com",
        "anticheat.online",
        "module.eac.com",
        "modules-cdn.eac-prod.on.epicgames.com",
        "download-alt.easyanticheat.net",
        "download.eac-cdn.com",
        "easyanticheat.com"
    ];

    public static IReadOnlyList<string> GameLiftRegionalHosts { get; } =
    [
        "gamelift-ping.us-east-1.api.aws",
        "gamelift-ping.us-east-2.api.aws",
        "gamelift-ping.us-west-1.api.aws",
        "gamelift-ping.us-west-2.api.aws",
        "gamelift-ping.eu-west-1.api.aws",
        "gamelift-ping.eu-central-1.api.aws",
        "gamelift-ping.eu-west-2.api.aws",
        "gamelift-ping.ap-south-1.api.aws",
        "gamelift-ping.ap-northeast-2.api.aws",
        "gamelift-ping.ap-northeast-1.api.aws",
        "gamelift-ping.ap-southeast-1.api.aws",
        "gamelift-ping.ap-southeast-2.api.aws",
        "gamelift-ping.sa-east-1.api.aws"
    ];
}
