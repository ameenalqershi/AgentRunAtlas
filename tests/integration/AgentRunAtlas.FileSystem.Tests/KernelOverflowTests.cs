using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace AgentRunAtlas.FileSystem.Tests;

public sealed class KernelOverflowTests
{
    [Fact]
    [Trait("Platform", "LinuxNative")]
    public void RealIsolatedInotifyQueueOverflowTriggersReconciliation()
    {
        int limit = int.Parse(File.ReadAllText("/proc/sys/fs/inotify/max_queued_events").Trim(),
            System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(limit, 1, 65536);
        var root = Directory.CreateTempSubdirectory("ara-inotify-").FullName;
        var queue = Directory.CreateDirectory(Path.Combine(root, "node_modules")).FullName;
        try
        {
            using var monitor = new ProjectFileMonitor(root);
            Assert.True(monitor.Refresh().Complete);
            int fd = Init(0x800 | 0x80000);
            Assert.True(fd >= 0);
            using var handle = new SafeFileHandle((IntPtr)fd, true);
            Assert.True(AddWatch(fd, queue, 0x100 | 0x200) >= 0); // CREATE and DELETE
            // Alternating event kinds cannot coalesce as identical adjacent records.
            var item = Path.Combine(queue, "item");
            for (int i = 0; i < limit / 2 + 2; i++)
            { using (File.Create(item)) { } File.Delete(item); }
            File.WriteAllText(Path.Combine(root, "observed"), "change");
            var buffer = new byte[65536];
            bool overflow = false;
            for (int i = 0; i < 128; i++)
            {
                var length = Read(fd, buffer, (nuint)buffer.Length);
                if (length <= 0)
                    break;
                int at = 0;
                while (at < length)
                {
                    uint mask = BitConverter.ToUInt32(buffer, at + 4);
                    if ((mask & 0x4000) != 0)
                        overflow = true;
                    at += 16 + checked((int)BitConverter.ToUInt32(buffer, at + 12));
                }
            }
            Assert.True(overflow, "Kernel must emit IN_Q_OVERFLOW on the isolated queue.");
            // Actual kernel evidence is bridged into the monitor recovery API;
            // this deliberately does not claim FileSystemWatcher's own queue overflowed.
            monitor.ReportOverflow();
            var result = monitor.Refresh();
            Assert.True(result.Complete);
            Assert.True(result.OverflowRecovery);
            Assert.Equal(new FileActivity("observed", FileChangeKind.Created), Assert.Single(result.Activities));
            Assert.Equal(1, result.WatchCount);
        }
        finally { Directory.Delete(root, true); }
    }
    [DllImport("libc", EntryPoint = "inotify_init1", SetLastError = true)]
    private static extern int Init(int flags);
    [DllImport("libc", EntryPoint = "inotify_add_watch", SetLastError = true)]
    private static extern int AddWatch(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mask);
    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint Read(int fd, [Out] byte[] data, nuint count);
}
