namespace AgentRunAtlas.Git.Tests;

internal static class ProcessFixture
{
    public static int Main(string[] args)
    {
        var mode = File.ReadAllText("fixture-mode");
        if (mode == "hang")
        {
            File.WriteAllText("fixture-pid", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Thread.Sleep(TimeSpan.FromMinutes(2));
        }
        if (mode is "stdout" or "stderr")
        {
            var stream = mode == "stdout" ? Console.OpenStandardOutput() : Console.OpenStandardError();
            var bytes = new byte[8192];
            for (int i = 0; i < 1024; i++)
                stream.Write(bytes);
        }
        if (mode == "utf8")
            Console.OpenStandardOutput().Write([0xff, 0xff]);
        if (mode == "fail")
            return 7;
        if (mode == "protocol-console" && OperatingSystem.IsWindows())
        {
            var window = GetConsoleWindow();
            if (window != IntPtr.Zero && IsWindowVisible(window))
                return 9;
            File.WriteAllText("console-probe", "no-visible-console");
        }
        if (mode.StartsWith("protocol-", StringComparison.Ordinal))
        {
            string sha = mode == "protocol-sha256" ? new string('a', 64) : new string('a', 40);
            string root = Directory.GetCurrentDirectory();
            if (mode == "protocol-environment" && Environment.GetEnvironmentVariable("GIT_ATLAS_SYNTHETIC_PROBE") is not null)
                return 9;
            string Next(string counter)
            {
                string path = "fixture-" + counter;
                int n = File.Exists(path) ? int.Parse(File.ReadAllText(path), System.Globalization.CultureInfo.InvariantCulture) : 0;
                File.WriteAllText(path, (n + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                return n == 0 ? "first" : "second";
            }
            if (args.Contains("--show-toplevel"))
                Console.WriteLine(root);
            else if (args.Contains("symbolic-ref"))
            {
                if (mode == "protocol-nohead")
                    return 1;
                if (mode == "protocol-brancherror")
                    return 7;
                if (mode == "protocol-badbranch")
                { Console.WriteLine("refs/tags/x"); return 0; }
                if (mode == "protocol-emptybranch")
                { Console.WriteLine("refs/heads/"); return 0; }
                if (mode == "protocol-longbranch")
                { Console.WriteLine("refs/heads/" + new string('x', 1025)); return 0; }
                Console.WriteLine("refs/heads/" + (mode == "protocol-headrace" && Next("branch") == "second" ? "other" : "trunk"));
            }
            else if (args.Contains("--verify"))
            {
                if (mode == "protocol-nohead")
                    return 1;
                if (mode == "protocol-badhead")
                { Console.WriteLine("not-a-sha"); return 0; }
                if (mode.StartsWith("protocol-invalidhex-", StringComparison.Ordinal))
                {
                    Console.WriteLine(new string('a', 39) + mode[^1]);
                    return 0;
                }
                Console.WriteLine(sha);
            }
            else if (args.Contains("for-each-ref"))
            {
                if (mode == "protocol-badref")
                    Console.WriteLine("bad");
                else if (mode == "protocol-badrefsha")
                    Console.WriteLine("bad\0refs/heads/trunk");
                else if (mode == "protocol-longref")
                    Console.WriteLine(sha + "\0refs/heads/" + new string('x', 1024));
                else if (mode == "protocol-manyrefs")
                    for (int i = 0; i < 4097; i++)
                        Console.WriteLine(sha + "\0refs/heads/b" + i);
                else if (mode == "protocol-duplicateref")
                { Console.WriteLine(sha + "\0refs/heads/trunk"); Console.WriteLine(sha + "\0refs/heads/trunk"); }
                else if (mode == "protocol-namespace")
                    Console.WriteLine(sha + "\0refs/tags/x");
                else
                    Console.WriteLine(sha + "\0refs/heads/" + (mode == "protocol-refrace" && Next("refs") == "second" ? "other" : "trunk"));
            }
            else if (args.Contains("worktree"))
            {
                if (mode == "protocol-manytrees")
                {
                    for (int i = 0; i < 1025; i++)
                        Console.Write("worktree " + Path.Combine(root, "external-" + i) + "\0HEAD " + sha + "\0detached\0\0");
                }
                else if (mode == "protocol-duplicatetree")
                { string tree = "worktree " + root + "\0HEAD " + sha + "\0branch refs/heads/trunk\0\0"; Console.Write(tree + tree); }
                else if (mode == "protocol-longtree")
                    Console.Write("worktree " + root + new string('x', 4097) + "\0HEAD " + sha + "\0\0");
                else if (mode == "protocol-baretree")
                    Console.Write("worktree " + root + "\0HEAD " + sha + "\0bare\0branch refs/heads/trunk\0\0");
                else if (mode == "protocol-detachedbranch")
                    Console.Write("worktree " + root + "\0HEAD " + sha + "\0detached\0branch refs/heads/trunk\0\0");
                else if (mode == "protocol-emptytrees")
                    Console.Write("");
                else if (mode == "protocol-unfinishedtree")
                    Console.Write("worktree " + root + "\0HEAD " + sha);
                else if (mode == "protocol-treerace")
                    Console.Write("worktree " + root + "\0HEAD " + sha + "\0branch refs/heads/trunk\0" + (Next("trees") == "second" ? "locked\0" : "") + "\0");
                else if (mode == "protocol-badtree")
                    Console.Write("worktree relative\0HEAD " + sha + "\0\0");
                else if (mode == "protocol-unknownfield")
                    Console.Write("worktree " + root + "\0unknown-field\0\0");
                else if (mode == "protocol-missingtree")
                    Console.Write("worktree " + root + "\0\0");
                else
                    Console.Write("worktree " + root + "\0HEAD " + sha + "\0branch refs/heads/trunk\0\0");
            }
            else if (args.Contains("status"))
            {
                if (mode == "protocol-badstatus")
                    Console.Write("invalid\0");
                if (mode == "protocol-unterminated")
                    Console.Write("?? file");
            }
            else if (args.Contains("--is-shallow-repository"))
                Console.WriteLine(mode == "protocol-badshallow" ? "maybe" : "false");
            else if (args.Contains("rev-list"))
            {
                _ = Console.In.ReadToEnd();
                if (mode == "protocol-historyerror")
                    return 7;
                if (mode == "protocol-whitespacehistory")
                { Console.WriteLine("   "); return 0; }
                if (mode == "protocol-manyparents")
                { Console.WriteLine(string.Join(" ", Enumerable.Repeat(sha, 130))); return 0; }
                if (mode == "protocol-manyhistory")
                { for (int i = 0; i < 4; i++) Console.WriteLine(i.ToString("x40")); return 0; }
                Console.WriteLine(mode == "protocol-badhistory" ? "invalid" : mode == "protocol-cycle" ? sha + " " + sha : sha);
            }
            else
                return 8;
        }
        return 0;
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);
}
