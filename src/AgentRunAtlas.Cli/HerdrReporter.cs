using System.Diagnostics;

namespace AgentRunAtlas.Cli;

/// <summary>Shows one display-only token beside the current Herdr pane, through the documented
/// <c>herdr pane report-metadata</c> command. Atlas does not read from Herdr or control it. The token
/// expires on its own, so it disappears when Atlas stops.</summary>
internal sealed class HerdrReporter(string executable, string pane)
{
    private const string Source = "custom:agentrunatlas";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);
    private long sequence = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private int failures;
    private long skipUntil;

    public static HerdrReporter? Create()
    {
        var pane = Environment.GetEnvironmentVariable("HERDR_PANE_ID");
        if (Environment.GetEnvironmentVariable("HERDR_ENV") != "1" || string.IsNullOrEmpty(pane) || pane.StartsWith('-'))
            return null;
        var binary = Environment.GetEnvironmentVariable("HERDR_BIN_PATH");
        return new(binary is not null && Path.IsPathFullyQualified(binary) ? binary : "herdr", pane);
    }

    public async Task ReportAsync(string headline, TimeSpan interval, CancellationToken cancellationToken)
    {
        // An unavailable Herdr must not slow the panel: wait longer after each failure.
        if (Environment.TickCount64 < skipUntil)
            return;
        var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (var argument in new[] { "pane", "report-metadata", pane, "--source", Source, "--token", "atlas=" + headline[..Math.Min(80, headline.Length)],
            "--seq", (++sequence).ToString(), "--ttl-ms", ((long)Math.Max(15_000, interval.TotalMilliseconds * 4)).ToString() })
            start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return;
            process.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Limit);
            try
            {
                await Task.WhenAll(process.WaitForExitAsync(timeout.Token), process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, timeout.Token),
                    process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token));
                failures = process.ExitCode == 0 ? 0 : failures + 1;
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                cancellationToken.ThrowIfCancellationRequested();
                failures++;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { failures++; }
        if (failures > 0)
            skipUntil = Environment.TickCount64 + (long)TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, failures))).TotalMilliseconds;
    }
}
