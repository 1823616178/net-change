using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace NetModeChange.Services;

internal static class ElevatedPowerShellRunner
{
    public static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NetModeChange");

    private static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);

    public static async Task<string> RunAsync(
        string scriptContent,
        string filePrefix,
        string cancelledMessage,
        string defaultErrorMessage,
        CancellationToken ct)
    {
        Directory.CreateDirectory(DataDirectory);
        CleanupStaleTempFiles();

        var runId = Guid.NewGuid().ToString("N");
        var scriptPath = Path.Combine(DataDirectory, $"{filePrefix}-{runId}.ps1");
        var resultPath = Path.Combine(DataDirectory, $"{filePrefix}-{runId}.txt");

        await File.WriteAllTextAsync(scriptPath, scriptContent, Utf8Bom, ct).ConfigureAwait(false);

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Verb = "runas",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\" \"{resultPath}\"",
        };

        bool processFinished = false;
        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("无法启动管理员 PowerShell 进程。");
            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
                processFinished = true;
            }
            catch
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    processFinished = process.HasExited;
                }
                catch
                {
                    processFinished = process.HasExited;
                }
                throw;
            }

            var output = File.Exists(resultPath)
                ? (await File.ReadAllTextAsync(resultPath, ct).ConfigureAwait(false)).Trim()
                : string.Empty;

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(output)
                    ? defaultErrorMessage
                    : output);
            }

            return output;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            processFinished = true;
            throw new InvalidOperationException(cancelledMessage, ex);
        }
        finally
        {
            // Only delete temp files immediately if the elevated child is no longer reading/writing them;
            // otherwise stale files will be cleaned up automatically on the next run.
            if (processFinished)
            {
                TryDeleteFile(scriptPath);
                TryDeleteFile(resultPath);
            }
        }
    }

    public static string EscapeSingleQuoted(string value) => value.Replace("'", "''");

    private static void CleanupStaleTempFiles()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-10);
            foreach (var pattern in new[] { "route-op-*.ps1", "route-op-*.txt", "wcm-repair-*.ps1", "wcm-repair-*.txt" })
            {
                foreach (var file in Directory.EnumerateFiles(DataDirectory, pattern))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                        {
                            File.Delete(file);
                        }
                    }
                    catch
                    {
                    }
                }
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
