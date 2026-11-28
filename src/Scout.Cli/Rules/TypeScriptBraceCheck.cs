using System.Diagnostics;
using System.Text.Json;

namespace Scout.Cli.Rules;

internal static class TypeScriptBraceCheck
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs"
    };

    internal static bool Supports(string path) => Extensions.Contains(Path.GetExtension(path));

    internal static Dictionary<string, int[]> Find(string repositoryRoot, string[] paths)
    {
        if (paths.Length == 0)
        {
            return [];
        }

        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "sidecar", "scout-ts-sidecar.mjs"));
        start.ArgumentList.Add("--check-if-braces");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Node.js.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(JsonSerializer.Serialize(new { rootPath = repositoryRoot, paths }));
        process.StandardInput.Close();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Could not check conditional braces: {error.GetAwaiter().GetResult().Trim()}");
        }

        return JsonSerializer.Deserialize<Dictionary<string, int[]>>(output.GetAwaiter().GetResult())
            ?? throw new InvalidOperationException("The TypeScript brace checker returned no result.");
    }
}
