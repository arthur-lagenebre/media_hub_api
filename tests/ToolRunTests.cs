using System.Diagnostics;
using System.Text;
using MediaHub.Media;

namespace MediaHub.Tests;

/// <summary>Lancer un outil extérieur : ce qu'il reçoit, ce qu'il rend, et son arrêt. De faux outils jouent ffmpeg.</summary>
public sealed class ToolRunTests : IDisposable
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);

    private readonly string _folder = Directory.CreateTempSubdirectory("media-hub-api-").FullName;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public async Task TheOutputTheErrorsAndTheCodeAreGiven()
    {
        File.WriteAllBytes(At("sortie"), [0x00, 0xFF, 0x0D, 0x0A, 0xE9]);
        File.WriteAllText(At("erreurs"), "piste « é » absente");
        ToolOutput done = await ToolRun.RunAsync(Tool(windows: "type \"%~dp0sortie\"\r\ntype \"%~dp0erreurs\" 1>&2\r\nexit /b 3", unix: "cat \"$d/sortie\"\ncat \"$d/erreurs\" >&2\nexit 3"), [], Long, Cancel);

        Assert.Equal((3, "piste « é » absente"), (done.Code, done.Errors));
        Assert.Equal([0x00, 0xFF, 0x0D, 0x0A, 0xE9], done.Output);
    }

    [Fact]
    public async Task ArgumentsWithSpacesStayWhole()
    {
        ToolOutput done = await ToolRun.RunAsync(Tool(windows: "echo [%~1][%~2][%~3]", unix: "echo \"[$1][$2][$3]\""), ["un film.mkv", "", "b"], Long, Cancel);

        Assert.Equal("[un film.mkv][][b]", Encoding.UTF8.GetString(done.Output).Trim());
    }

    /// <summary>Un outil qui écrit beaucoup des deux côtés ne doit pas se bloquer sur un tuyau plein.</summary>
    [Fact]
    public async Task LargeOutputsDoNotBlockTheTool()
    {
        File.WriteAllText(At("gros"), new string('x', 1_000_000));
        ToolOutput done = await ToolRun.RunAsync(Tool(windows: "type \"%~dp0gros\" 1>&2\r\ntype \"%~dp0gros\"", unix: "cat \"$d/gros\" >&2\ncat \"$d/gros\""), [], Long, Cancel);

        Assert.Equal((1_000_000, 1_000_000), (done.Output.Length, done.Errors.Length));
    }

    [Fact]
    public async Task TheInputIsGivenWhole()
    {
        byte[] input = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, 30_000).Select(x => $"{x}\r\n")));
        ToolOutput done = await ToolRun.RunAsync(Reader(), [], Long, Cancel, input);

        Assert.Equal(input, done.Output);
    }

    /// <summary>Sans entrée donnée, l'outil lit une entrée vide : il ne doit pas attendre celle du serveur.</summary>
    [Fact]
    public async Task WithoutInputTheToolReadsNothing()
    {
        ToolOutput done = await ToolRun.RunAsync(Reader(), [], Long, Cancel);

        Assert.Empty(done.Output);

        using Process process = ToolRun.Start(Reader(), []);
        Assert.Empty(await process.StandardOutput.ReadToEndAsync(Cancel).WaitAsync(Long, Cancel));
    }

    [Fact]
    public async Task AToolThatDoesNotReadItsInputIsNotAnError()
    {
        ToolOutput done = await ToolRun.RunAsync(Tool(windows: "echo fini", unix: "echo fini"), [], Long, Cancel, new byte[5_000_000]);

        Assert.Equal((0, "fini"), (done.Code, Encoding.UTF8.GetString(done.Output).Trim()));
    }

    [Fact]
    public async Task AnAbsentToolSaysSo()
    {
        ToolFailure failure = await Assert.ThrowsAsync<ToolFailure>(() => ToolRun.RunAsync(At("absent"), [], Long, Cancel));

        Assert.Contains("absent", failure.Message);
    }

    [Fact]
    public async Task AToolThatLastsTooLongIsStopped()
    {
        ToolFailure failure = await Assert.ThrowsAsync<ToolFailure>(() => ToolRun.RunAsync(Sleeper(), [], TimeSpan.FromSeconds(1), Cancel));

        Assert.Equal("délai de 1 secondes dépassé", failure.Message);
        await StoppedAsync();
    }

    /// <summary>Le client est parti : c'est un abandon, pas une panne de l'outil.</summary>
    [Fact]
    public async Task AnAbandonedToolIsStopped()
    {
        using var gone = new CancellationTokenSource();
        Task<ToolOutput> running = ToolRun.RunAsync(Sleeper(), [], Long, gone.Token);
        await StartedAsync();
        gone.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await StoppedAsync();
    }

    [Fact]
    public async Task StoppingAToolThatIsOverDoesNothing()
    {
        using Process process = ToolRun.Start(Tool(windows: "exit /b 4", unix: "exit 4"), []);
        await process.WaitForExitAsync(Cancel);
        ToolRun.Stop(process);

        Assert.Equal(4, process.ExitCode);
    }

    [Fact]
    public void StoppingAToolThatNeverStartedDoesNothing()
    {
        using var process = new Process();

        ToolRun.Stop(process);
    }

    // ---- outils

    private string At(string name) => Path.Combine(_folder, name);

    /// <summary>Un outil qui rend ce qu'il lit.</summary>
    private string Reader() => Tool(windows: "\"%SystemRoot%\\System32\\findstr.exe\" /r \"^\"\r\nexit /b 0", unix: "cat");

    /// <summary>Un outil qui lance un autre programme puis attend : le fichier « tenu » reste ouvert tant que l'un des deux tourne.</summary>
    private string Sleeper() => Tool(windows: "ping -n 60 127.0.0.1 >\"%~dp0tenu\"", unix: "echo $$ > \"$d/tenu\"\nexec sleep 60");

    private async Task StartedAsync()
    {
        while (!File.Exists(At("tenu")) || new FileInfo(At("tenu")).Length == 0)
            await Task.Delay(20, Cancel);
    }

    /// <summary>Attend que l'outil et son enfant soient arrêtés, au plus 20 s : bien moins que leur durée.</summary>
    private async Task StoppedAsync()
    {
        var watch = Stopwatch.StartNew();

        while (File.Exists(At("tenu")) && Running())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "l'outil tourne encore");
            await Task.Delay(20, Cancel);
        }
    }

    private bool Running()
    {
        if (!OperatingSystem.IsWindows())
            return Directory.Exists($"/proc/{File.ReadAllText(At("tenu")).Trim()}");

        try
        {
            using FileStream alone = new(At("tenu"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>Un faux outil ; `$d` est son dossier sous Unix.</summary>
    private string Tool(string windows, string unix)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(At("outil.cmd"), $"@echo off\r\n{windows}\r\n");

            return At("outil.cmd");
        }

        File.WriteAllText(At("outil"), $"#!/bin/sh\nd=$(dirname \"$0\")\n{unix}\n");
        File.SetUnixFileMode(At("outil"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return At("outil");
    }
}
