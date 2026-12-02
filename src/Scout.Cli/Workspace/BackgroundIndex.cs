using System.Diagnostics;

namespace Scout.Cli.Workspace;

/// <summary>
/// Starts the slow part of indexing (embedding the cards, minutes on a CPU the first time) as a separate process, so a hook never waits for it:
/// the session works by words and history at once and by meaning as soon as the vectors land. One run at a time per kernel.
/// </summary>
internal static class BackgroundIndex
{
    private const string LockFile = "retrieval/embedding.lock";
    private const int StaleLockHours = 3;
    private const string EntryAssemblyName = "scout";

    internal static void StartEmbeddings(string repository, string kernel)
    {
        try
        {
            var lockPath = Path.Combine(kernel, LockFile);
            if (File.Exists(lockPath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(lockPath) < TimeSpan.FromHours(StaleLockHours))
            {
                return;
            }

            // Only the scout program starts it: a test host or another program that merely uses this library must not spawn itself.
            var program = Environment.ProcessPath;
            if (program is null || System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name != EntryAssemblyName)
            {
                return;
            }

            File.WriteAllText(lockPath, DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
            var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            if (Path.GetFileNameWithoutExtension(program).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "scout.dll"));
            }

            foreach (var argument in new[] { "index", repository, "--kernel", kernel, "--embeddings", WorkspaceVectors.AutomaticModel, "--release-lock" })
            {
                start.ArgumentList.Add(argument);
            }

            Process.Start(start);
        }
        catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // The background run is an optimisation: the session carries on without it.
        }
    }

    internal static void Release(string kernel)
    {
        var lockPath = Path.Combine(kernel, LockFile);
        if (File.Exists(lockPath))
        {
            File.Delete(lockPath);
        }
    }
}
