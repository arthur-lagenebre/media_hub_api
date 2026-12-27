using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace MediaHub.Media;

/// <summary>Ce qu'un outil (ffmpeg, ffprobe) a rendu : son code de sortie, sa sortie standard et ce qu'il a écrit en erreur.</summary>
public sealed record ToolOutput(int Code, byte[] Output, string Errors);

/// <summary>Un outil qui ne démarre pas ou ne finit pas à temps.</summary>
public sealed class ToolFailure(string message) : Exception(message);

/// <summary>Un outil lancé sans console ni entrée, attendu au plus un temps donné.</summary>
public static class ToolRun
{
    /// <summary>Lance `tool` et attend sa fin ; ToolFailure s'il ne démarre pas ou dépasse `timeout` (il est alors arrêté).</summary>
    public static async Task<ToolOutput> RunAsync(string tool, IEnumerable<string> arguments, TimeSpan timeout, CancellationToken cancel, byte[]? input = null)
    {
        using Process process = Start(tool, arguments, input is not null);
        Task<byte[]> output = ReadAllAsync(process.StandardOutput.BaseStream);
        Task feeding = input is null ? Task.CompletedTask : FeedAsync(process, input);
        Task<string> errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            Stop(process);

            if (cancel.IsCancellationRequested)
                throw;

            throw new ToolFailure($"délai de {timeout.TotalSeconds:0} secondes dépassé");
        }

        await feeding;

        return new ToolOutput(process.ExitCode, await output, await errors);
    }

    /// <summary>Démarre `tool`, sortie standard et erreurs redirigées, l'entrée fermée sauf `keepInput` ; ToolFailure s'il ne démarre pas.</summary>
    public static Process Start(string tool, IEnumerable<string> arguments, bool keepInput = false)
    {
        var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true, StandardErrorEncoding = Encoding.UTF8 };

        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);

        try
        {
            Process process = Process.Start(start) ?? throw new ToolFailure($"{Path.GetFileName(tool)} ne démarre pas");
            if (!keepInput)
                process.StandardInput.Close();

            return process;
        }
        catch (Win32Exception e)
        {
            throw new ToolFailure(e.Message);
        }
    }

    /// <summary>Arrête l'outil s'il tourne encore.</summary>
    public static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(true);
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
    }

    /// <summary>Donne `input` à l'outil puis ferme son entrée ; un outil qui s'arrête sans tout lire n'est pas une erreur ici.</summary>
    private static async Task FeedAsync(Process process, byte[] input)
    {
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(input);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
        }
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);

        return copy.ToArray();
    }
}
