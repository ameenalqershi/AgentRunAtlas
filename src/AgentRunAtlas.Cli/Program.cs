using AgentRunAtlas.Cli;

using var cancellation = new CancellationTokenSource();
void Cancel()
{
    try
    { cancellation.Cancel(); }
    catch (ObjectDisposedException) { }
}
// A detached host must survive the terminal that started it.
bool detached = Environment.GetEnvironmentVariable("ATLAS_DETACHED") == "1";
using var hangup = OperatingSystem.IsWindows() ? null : System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGHUP, c =>
{
    c.Cancel = true;
    if (!detached)
        Cancel();
});
using var interrupt = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, c =>
{
    c.Cancel = true;
    if (!detached)
        Cancel();
});
using var terminate = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; Cancel(); });
return await new AtlasCli(Console.Out, Console.Error, Console.In, Console.OpenStandardInput, interactive: !Console.IsInputRedirected && !Console.IsOutputRedirected)
    .RunAsync(args, cancellation.Token);
