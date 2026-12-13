using AutoZapret.Core;
using AutoZapret.Infrastructure;

namespace AutoZapret.Tests;

public sealed class StrategyImporterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "AutoZapret.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Import_ExtractsOneEngineCommandWithoutExecutingScript()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "general.bat");
        await File.WriteAllTextAsync(file, "@echo off\r\n%~dp0bin\\winws.exe --wf-tcp=80,443 --hostlist=%~dp0lists\\list-general.txt", cancellationToken);
        var strategy = await new StrategyImporter().ImportAsync(file, "test", StrategyOrigin.Custom, cancellationToken);
        Assert.Equal(EngineKind.Zapret1, strategy.Engine);
        Assert.Contains(strategy.Arguments, value => value.Contains("${PACK_LISTS}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("%~dp0bin\\winws.exe --wf-tcp=443 & calc.exe")]
    [InlineData("%~dp0bin\\winws.exe --wf-tcp=443 | more")]
    [InlineData("%~dp0bin\\winws.exe --lua-init=print('x')")]
    public async Task Import_RejectsShellAndInlineLua(string content)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".cmd");
        await File.WriteAllTextAsync(file, content, cancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => new StrategyImporter().ImportAsync(file, "test", StrategyOrigin.Custom, cancellationToken));
    }

    [Fact]
    public async Task Import_RejectsMultipleEngineCommands()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "two.bat");
        await File.WriteAllTextAsync(file, "winws.exe --wf-tcp=443\r\nwinws.exe --wf-tcp=80", cancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => new StrategyImporter().ImportAsync(file, "test", StrategyOrigin.Custom, cancellationToken));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
