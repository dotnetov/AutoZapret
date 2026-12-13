namespace AutoZapret.Core;

public static class CuratedStrategyCatalog
{
    private static readonly (string Name, string Value)[] SplitModes =
    [
        ("Multidisorder Midsld", "multidisorder:pos=midsld"),
        ("Multidisorder 1+Midsld", "multidisorder:pos=1,midsld"),
        ("Multisplit", "multisplit:pos=1,midsld"),
        ("Fake split", "fakedsplit:tcp_md5")
    ];

    private static readonly (string Name, string Value)[] FakeModes =
    [
        ("Default", "fake:blob=fake_default_tls:tcp_md5:repeats=6"),
        ("Random SNI", "fake:blob=fake_default_tls:tcp_md5:repeats=6:tls_mod=rnd,rndsni"),
        ("Random SNI x11", "fake:blob=fake_default_tls:tcp_md5:repeats=11:tls_mod=rnd,rndsni")
    ];

    public static IReadOnlyList<StrategyDefinition> CreateZapret2Profiles(string revision = "builtin-v1")
    {
        var result = new List<StrategyDefinition>();
        var index = 0;
        foreach (var split in SplitModes)
        foreach (var fake in FakeModes)
        {
            index++;
            result.Add(new StrategyDefinition
            {
                Id = $"curated:zapret2:{index:00}",
                DisplayName = $"Z2 {split.Name} · {fake.Name}",
                Engine = EngineKind.Zapret2,
                Origin = StrategyOrigin.Curated,
                ProviderId = "autozapret-zapret2",
                Revision = revision,
                CompatibleEngineVersion = "1.0.2",
                Arguments = BuildZapret2Arguments(split.Value, fake.Value)
            });
        }
        return result;
    }

    private static List<string> BuildZapret2Arguments(string split, string fake) =>
    [
        "--wf-tcp-out=80,443",
        "--wf-udp-out=443,19294-19344,50000-50100",
        "--lua-init=@${PACK_ROOT}\\lua\\zapret-lib.lua",
        "--lua-init=@${PACK_ROOT}\\lua\\zapret-antidpi.lua",
        "--blob=quic_google:${PACK_ROOT}\\files\\fake\\quic_initial_www_google_com.bin",

        "--filter-tcp=80", "--filter-l7=http", "--hostlist=${OVERLAYS}\\domains.txt", "--hostlist-exclude=${OVERLAYS}\\domains-exclude.txt",
        "--payload=http_req", "--lua-desync=fake:blob=fake_default_http:tcp_md5", "--lua-desync=fakedsplit:tcp_md5", "--new=web-http",

        "--filter-tcp=443", "--filter-l7=tls", "--hostlist=${OVERLAYS}\\domains.txt", "--hostlist-exclude=${OVERLAYS}\\domains-exclude.txt",
        "--payload=tls_client_hello", $"--lua-desync={fake}", $"--lua-desync={split}", "--new=web-tls",

        "--filter-udp=443", "--filter-l7=quic", "--hostlist=${OVERLAYS}\\domains.txt", "--hostlist-exclude=${OVERLAYS}\\domains-exclude.txt",
        "--payload=quic_initial", "--lua-desync=fake:blob=quic_google:repeats=11", "--new=quic",

        "--filter-l7=wireguard,stun,discord", "--payload=wireguard_initiation,wireguard_cookie,stun,discord_ip_discovery",
        "--lua-desync=fake:blob=0x00000000000000000000000000000000:repeats=2"
    ];
}
