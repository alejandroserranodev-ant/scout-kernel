using System.ComponentModel;
using System.Diagnostics;

namespace Scout.Cli.Commands;

internal static class GitCommand
{
    internal const string Verb = "git";

    internal static async Task<int> RunAsync(
        IReadOnlyList<string> arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        string? kernel = null;
        var operation = 0;
        if (arguments.Count >= 2 && arguments[0] == "--kernel")
        {
            kernel = Path.GetFullPath(arguments[1]);
            operation = 2;
        }

        if (arguments.Count <= operation || arguments[operation] is not ("pull" or "rebase" or "fetch"))
        {
            await error.WriteLineAsync("usage: scout git [--kernel <path>] pull|rebase|fetch [git arguments]").ConfigureAwait(false);
            return ExitCodes.Usage;
        }

        var gitExitCode = await RunGitAsync(arguments.Skip(operation), cancellationToken).ConfigureAwait(false);
        if (gitExitCode != 0)
        {
            return gitExitCode;
        }

        var repository = await FindRootAsync(cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync("Git succeeded. Refreshing Scout for the current checkout.").ConfigureAwait(false);
        return await UpdateCommand.RunAsync(kernel is null ? [repository] : [repository, "--output", kernel],
            output, error, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> RunGitAsync(IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        using var process = StartGit(arguments, capture: false);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }

    private static async Task<string> FindRootAsync(CancellationToken cancellationToken)
    {
        using var process = StartGit(["rev-parse", "--show-toplevel"], capture: true);
        var root = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode == 0 && root.TrimEnd().Length > 0
            ? root.TrimEnd()
            : throw new InvalidOperationException("Git could not determine the root of this checkout.");
    }

    private static Process StartGit(IEnumerable<string> arguments, bool capture)
    {
        var start = new ProcessStartInfo("git") { UseShellExecute = false, RedirectStandardOutput = capture };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            return Process.Start(start) ?? throw new InvalidOperationException("Could not start Git.");
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException("Git must be installed and available on PATH.", exception);
        }
    }
}
