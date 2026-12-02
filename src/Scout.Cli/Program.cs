using System.Text;
using Scout.Cli;

// Agents read this output as UTF-8; the console's legacy code page would turn every non-ASCII character into a replacement mark.
Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

return await ScoutCommandLine.RunAsync(
    args,
    Console.Out,
    Console.Error,
    cancellation.Token);
