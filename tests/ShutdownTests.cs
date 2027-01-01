using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace MediaHub.Tests;

/// <summary>L'arrêt du vrai serveur par SIGTERM, comme `docker stop`.</summary>
public sealed class ShutdownTests : IDisposable
{
    private const string Password = "mot de passe essai";

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-stop-").FullName;

    private string Inbox => Path.Combine(_folder, "data", "inbox");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Fact]
    public async Task AnUploadInProgressIsCutAndCleanedBeforeDockerKills()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows n'a pas de SIGTERM");
        CancellationToken cancel = TestContext.Current.CancellationToken;
        int port = FreePort();
        using Process server = Start(port);

        try
        {
            string token = await SignInAsync(port, cancel);
            using TcpClient sender = new();
            await sender.ConnectAsync(IPAddress.Loopback, port, cancel);
            await sender.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"POST /api/inbox?name=film.mkv HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer {token}\r\nContent-Length: 1000000\r\n\r\nabc"), cancel);

            for (int i = 0; i < 100 && Files().Length == 0; i++)
                await Task.Delay(100, cancel);

            Assert.Equal(["film.mkv.part"], Files());
            var clock = Stopwatch.StartNew();
            using var signal = Process.Start("kill", ["-TERM", $"{server.Id}"]);
            await server.WaitForExitAsync(cancel);

            Assert.InRange(clock.Elapsed.TotalSeconds, 0, 9);
            Assert.Equal(0, server.ExitCode);
            Assert.Empty(Files());
        }
        finally
        {
            if (!server.HasExited)
                server.Kill();
        }
    }

    private string[] Files() => Directory.Exists(Inbox) ? [.. Directory.EnumerateFiles(Inbox, "*", SearchOption.AllDirectories).Select(x => Path.GetFileName(x))] : [];

    private Process Start(int port)
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "media-hub-api.dll")]) { WorkingDirectory = _folder };

        foreach (string name in start.Environment.Keys.Where(x => x.StartsWith("HUB_", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(name);

        start.Environment["HUB_DATA"] = Path.Combine(_folder, "data");
        start.Environment["HUB_SRV"] = Path.Combine(_folder, "srv");
        start.Environment["HUB_PASSWORD"] = Password;
        start.Environment["HUB_PORT"] = $"{port}";
        start.Environment["HUB_INBOX_KEEP_FREE"] = "0";

        return Process.Start(start)!;
    }

    /// <summary>Attend que le serveur réponde, 30 s au plus, et rend le jeton du premier compte.</summary>
    private static async Task<string> SignInAsync(int port, CancellationToken cancel)
    {
        using HttpClient client = new();

        for (int i = 0; ; i++)
        {
            try
            {
                using HttpResponseMessage reply = await client.PostAsJsonAsync($"http://127.0.0.1:{port}/api/token", new { password = Password }, cancel);

                return JsonNode.Parse(await reply.Content.ReadAsStringAsync(cancel))!["token"]!.GetValue<string>();
            }
            catch (HttpRequestException) when (i < 150)
            {
                await Task.Delay(200, cancel);
            }
        }
    }

    private static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
