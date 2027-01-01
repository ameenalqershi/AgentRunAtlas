using AgentRunAtlas.Host;
using AgentRunAtlas.Host.State;
using Photino.NET;

namespace AgentRunAtlas.Desktop;

/// <summary>A window over the same local dashboard that a browser shows. The page signs in with a one-time
/// link and has no extra rights: no bridge from the page to this program exists.</summary>
internal static class Program
{
    [STAThread]
    private static int Main()
    {
        try
        {
            // The window needs the first thread of the process, so nothing may move this method to another.
            var state = AtlasState.Open();
            var session = HostSession.AcquireAsync(state).GetAwaiter().GetResult();
            try
            {
                Show(state, session);
            }
            finally { session.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            return 0;
        }
        catch (Exception ex) when (ex is AtlasException or DllNotFoundException or ApplicationException)
        {
            Console.Error.WriteLine(ex is DllNotFoundException ? $"The web view of this system is missing. See docs/getting-started.md, or use `agentrunatlas open`.\n{ex.Message}" : ex.Message);
            return 1;
        }
    }

    private static void Show(AtlasState state, HostSession session)
    {
        using var closed = new CancellationTokenSource();
        var window = new PhotinoWindow()
            .SetLogVerbosity(0)
            .SetTitle("AgentRunAtlas")
            .SetUseOsDefaultSize(false)
            .SetSize(1280, 860)
            .SetMinSize(380, 480)
            .Center()
            .SetDevToolsEnabled(false)
            .SetContextMenuEnabled(false)
            .SetTemporaryFilesPath(Path.Combine(state.Home, "desktop"));
        var icon = Path.Combine(AppContext.BaseDirectory, "icon.png");
        if (!OperatingSystem.IsWindows() && File.Exists(icon))
            window.SetIconFile(icon);
        window.Load(new Uri(session.CreateLinkAsync().GetAwaiter().GetResult()));
        var follow = Task.Run(() => FollowAsync(window, session, closed.Token));
        window.WaitForClose();
        closed.Cancel();
        follow.GetAwaiter().GetResult();
    }

    private static async Task FollowAsync(PhotinoWindow window, HostSession session, CancellationToken closed)
    {
        while (!closed.IsCancellationRequested)
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), closed);
                if (!await session.FollowAsync())
                    continue;
                var link = new Uri(await session.CreateLinkAsync(closed));
                window.Invoke(() => window.Load(link));
            }
            catch (OperationCanceledException) { }
            // The host may stop between two calls. The page states that it is offline.
            catch (AtlasException) { }
    }
}
