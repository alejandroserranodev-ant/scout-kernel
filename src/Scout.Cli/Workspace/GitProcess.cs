using System.Diagnostics;
using System.Text;

namespace Scout.Cli.Workspace;

/// <summary>
/// Runs read-only git commands against a repository and returns their output; a failure is an absent answer, never an exception,
/// so everything built on it degrades to "no git information" instead of failing a hook or a compile.
/// </summary>
internal static class GitProcess
{
    internal static async Task<string?> RunAsync(string repository, IEnumerable<string> arguments, CancellationToken cancellationToken = default)
    {
        try
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = repository,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start);
            if (process is null)
            {
                return null;
            }

            var output = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return process.ExitCode == 0 ? output : null;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
