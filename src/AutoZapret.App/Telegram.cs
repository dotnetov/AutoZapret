using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;

namespace AutoZapret.App;

public partial class MainWindow
{
    private const string ProxyHash = "859575CED24C65FADFA189BEF8C75611F3F0A149633E553320434625FA84D67A";

    private async void TelegramAction(object sender, RoutedEventArgs e)
    {
        TelegramButtons.IsEnabled = false;
        try
        {
            var start = sender == StartTelegram;
            var connect = sender == ConnectTelegram;
            var progress = new Progress<string>(message => TelegramStatus.Text = message);
            TelegramStatus.Text = "Подготовка…";
            TelegramStatus.Text = await Task.Run(() => RunTelegram(start, connect, progress));
        }
        catch (OperationCanceledException) { TelegramStatus.Text = "Время ожидания истекло."; }
        catch (SocketException) { TelegramStatus.Text = "Локальный прокси недоступен."; }
        catch (Exception ex) { TelegramStatus.Text = sender == ConnectTelegram ? "Проверьте запуск прокси и установку Telegram." : ex.Message; }
        finally { TelegramButtons.IsEnabled = true; }
    }

    private async Task<string> RunTelegram(bool start, bool connect, IProgress<string> progress)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoZapret", "TgWsProxy");
        var exe = Path.Combine(root, "TgWsProxy_windows.exe");
        var folder = Path.Combine(root, "TgWsProxy_data");
        var config = Path.Combine(folder, "config.json");
        if (start)
        {
            Directory.CreateDirectory(folder);
            if (!File.Exists(exe))
            {
                if (await Dispatcher.InvokeAsync(() => MessageBox.Show(this, "Скачать и запустить Flowseal TgWsProxy 1.12.0 (21 МБ)?", "Bypass Telegram",
                    MessageBoxButton.YesNo, MessageBoxImage.Question)) != MessageBoxResult.Yes) return "Загрузка отменена.";
                progress.Report("Загрузка с GitHub…");
                var tmp = Path.Combine(root, Guid.NewGuid() + ".tmp");
                try
                {
                    await DownloadTelegram(tmp, progress);
                    File.Move(tmp, exe);
                }
                finally { File.Delete(tmp); }
            }
            if (!File.Exists(config))
            {
                using var file = new FileStream(config, FileMode.CreateNew);
                JsonSerializer.Serialize(file, new { host = "127.0.0.1", port = 1443, secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), autostart = false });
            }
        }
        if (!File.Exists(config)) throw new InvalidOperationException("Сначала запустите прокси.");
        using var doc = JsonDocument.Parse(File.ReadAllText(config));
        var port = doc.RootElement.GetProperty("port").GetInt32();
        var secret = doc.RootElement.GetProperty("secret").GetString();
        if (doc.RootElement.GetProperty("host").GetString() != "127.0.0.1" || port is < 1 or > 65535 ||
            secret is not { Length: 32 } || !secret.All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("Проверьте локальный адрес и параметры прокси.");
        if (start)
        {
            progress.Report("Проверка и запуск прокси…");
            using var verified = File.OpenRead(exe);
            if (Convert.ToHexString(await SHA256.HashDataAsync(verified)) != ProxyHash)
                throw new InvalidDataException("Файл прокси изменён. Запуск отменён.");
            Process.Start(new ProcessStartInfo(exe, "--portable") { WorkingDirectory = root, UseShellExecute = false })?.Dispose();
            return "Запуск запрошен. Настройки и выход — в трее.";
        }
        else if (connect)
        {
            Process.Start(new ProcessStartInfo($"tg://proxy?server=127.0.0.1&port={port}&secret=dd{secret}") { UseShellExecute = true })?.Dispose();
            return "Подтвердите подключение в Telegram.";
        }
        else
        {
            progress.Report("Проверка Telegram через прокси…");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var clock = Stopwatch.StartNew();
            await ProbeTelegram(port, Convert.FromHexString(secret), timeout.Token);
            return $"Telegram DC2 ответил за {clock.ElapsedMilliseconds} мс · {DateTime.Now:HH:mm:ss}";
        }
    }

    private static async Task DownloadTelegram(string path, IProgress<string> progress)
    {
        using var http = new HttpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = timeout.Token;
        using var input = await http.GetStreamAsync("https://github.com/Flowseal/tg-ws-proxy/releases/download/v1.12.0/TgWsProxy_windows.exe", ct);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        var timer = Stopwatch.StartNew();
        var total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) != 0)
        {
            total += read;
            if (total > 24 * 1024 * 1024) throw new InvalidDataException("Превышен размер файла.");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            if (timer.ElapsedMilliseconds < 200) continue;
            progress.Report($"Загрузка · {total / 1048576d:F1} из 20,8 МБ");
            timer.Restart();
        }
        if (Convert.ToHexString(hash.GetHashAndReset()) != ProxyHash)
            throw new InvalidDataException("Контрольная сумма не совпала.");
    }

    private static byte[] Transform(byte[] bytes, byte[] seed, byte[] secret)
    {
        using var aes = Aes.Create();
        aes.Key = SHA256.HashData(seed[..32].Concat(secret).ToArray());
        var counter = seed[32..];
        var output = new byte[bytes.Length];
        for (var offset = 0; offset < bytes.Length; offset += 16)
        {
            var mask = aes.EncryptEcb(counter, PaddingMode.None);
            for (var i = 0; i < Math.Min(16, bytes.Length - offset); i++)
                output[offset + i] = (byte)(bytes[offset + i] ^ mask[i]);
            for (var i = 15; i >= 0 && ++counter[i] == 0; i--) { }
        }
        return output;
    }

    private static async Task ProbeTelegram(int port, byte[] secret, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, ct);
        using var stream = client.GetStream();
        var packet = RandomNumberGenerator.GetBytes(108);
        packet[0] = 0x62;
        packet[4] |= 1;
        packet.AsSpan(56, 4).Fill(0xdd);
        packet[60] = 2;
        packet[61] = 0;
        BitConverter.GetBytes(40).CopyTo(packet, 64);
        Array.Clear(packet, 68, 8);
        var now = DateTimeOffset.UtcNow;
        BitConverter.GetBytes((now.ToUnixTimeSeconds() << 32) | ((long)now.Millisecond << 22)).CopyTo(packet, 76);
        BitConverter.GetBytes(20).CopyTo(packet, 84);
        BitConverter.GetBytes(0xbe7e8ef1u).CopyTo(packet, 88);
        var seed = packet[8..56];
        var wire = Transform(packet, seed, secret);
        Array.Copy(packet, wire, 56);
        await stream.WriteAsync(wire, ct);
        Array.Reverse(seed);
        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, ct);
        var size = BitConverter.ToInt32(Transform(prefix, seed, secret));
        if (size is < 64 or > 4096) throw new InvalidDataException("Прокси не вернул ответ Telegram.");
        var response = new byte[4 + size];
        prefix.CopyTo(response, 0);
        await stream.ReadExactlyAsync(response.AsMemory(4), ct);
        var plain = Transform(response, seed, secret);
        if (BitConverter.ToInt64(plain, 4) != 0 || BitConverter.ToUInt32(plain, 24) != 0x05162463 ||
            !plain.AsSpan(28, 16).SequenceEqual(packet.AsSpan(92)))
            throw new InvalidDataException("Ответ Telegram не прошёл проверку.");
    }
}
