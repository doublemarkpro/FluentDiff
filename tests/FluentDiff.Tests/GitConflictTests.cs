using System.Diagnostics;
using System.Text;
using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class GitConflictTests
{
    private const string Main = "src/参数 [1].txt", Added = "src/参数 1.txt";
    private const string Adjacent = "adjacent.txt", Deleted = "deleted.txt";
    private const string Basis = "start\nanchor\nold\nkeep\nend\n";
    private const string Local = "本地开头\nanchor\nours\nkeep\nend\n";
    private const string Remote = "start\nanchor\ntheirs\nkeep\n传入结尾\n";

    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        var work = Directory.CreateTempSubdirectory("FluentDiff-Git-");
        try
        {
            var repo = new Repository(work);
            await repo.CreateAsync();
            await Reject<OperationCanceledException>(() => GitConflicts.ListAsync(repo.Root, new(true)));
            var list = await GitConflicts.ListAsync(repo.PathOf("src"));
            GitConflict At(string name) => list.Single(e => e.RelativePath == name);
            Check(list.Length == 4, "unexpected unmerged entries");
            var main = At(Main);
            Check(main.Supported && main.BaseId != null && main.LocalId != null && main.RemoteId != null &&
                main.Entries.Split('\0', StringSplitOptions.RemoveEmptyEntries).Length == 3, "missing stages");
            Check(main.Entries == await repo.Git("ls-files", "-u", "-z", "--", Main), "literal pathspec");
            Check(!At(Deleted).Supported && At(Deleted).RemoteId == null, "modify/delete must remain in Git");
            await Reject<IOException>(() => GitConflicts.ReadAsync(At(Deleted)));
            await Reject<IOException>(() => GitConflicts.VerifyAsync(main with { RelativePath = "../outside" }));

            // Stage 2 is the current branch, 3 is the incoming branch. The
            // worktree conflict markers must not be used to derive these.
            var input = await GitConflicts.ReadAsync(main);
            Check(input.Base == Basis && input.Local == Local && input.Remote == Remote, "wrong versions");
            string original = File.ReadAllText(main.FilePath);
            Check(input.Target.Content == original && original.Contains("<<<<<<<"), "wrong worktree snapshot");
            var m = ThreeWayMerge.Compare(input.Base, input.Local, input.Remote);
            Check(m.Unresolved == 1, "manual conflict");
            m.Choose(m.Blocks.Single(b => b.Kind == ThreeKind.Conflict).Index, ThreeChoice.Manual, "双方确认\n");
            const string merged = "本地开头\nanchor\n双方确认\nkeep\n传入结尾\n";
            Check(m.Result() == merged, "incorrect manual result");
            await GitConflicts.VerifyAsync(main);
            var saved = await input.Target.SaveAsync(m.Result());
            Check(File.ReadAllText(main.FilePath) == merged && saved.BackupPath != null &&
                File.ReadAllText(saved.BackupPath) == original, "worktree backup");
            await GitConflicts.VerifyAsync(main);
            Check(await repo.Git("ls-files", "-u", "-z", "--", Main) == main.Entries, "save staged implicitly");
            await Reject<IOException>(() => GitConflicts.StageAsync(At(Added), saved));
            using (File.Open(main.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                await Reject<IOException>(() => GitConflicts.StageAsync(main, saved));
            await GitConflicts.VerifyAsync(main);
            await GitConflicts.StageAsync(main, saved);
            using (File.Open(main.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            Check(await repo.Git("show", ":" + Main) == merged, "wrong stage 0");
            await Reject<IOException>(() => GitConflicts.VerifyAsync(main));
            await GitConflicts.VerifyAsync(At(Added)); // square brackets in Main must not match Added

            var auto = At(Adjacent);
            var text = await GitConflicts.ReadAsync(auto);
            var automatic = ThreeWayMerge.Compare(text.Base, text.Local, text.Remote);
            Check(automatic.Unresolved == 0 && automatic.Result() == "changed-a\nchanged-b\n", "adjacent Git edits");
            await GitConflicts.StageAsync(auto, await text.Target.SaveAsync(automatic.Result()));
            Check(await repo.Git("show", ":" + Adjacent) == automatic.Result(), "automatic staging");

            var both = At(Added);
            var add = await GitConflicts.ReadAsync(both);
            Check(both.Supported && both.BaseId == null && add.Base == "" && add.Local == "local\n" &&
                add.Remote == "other\n", "add/add stages");
            Check(ThreeWayMerge.Compare(add.Base, add.Local, add.Remote).Unresolved == 1, "add/add conflict");
            File.WriteAllText(both.FilePath, "external edit\n");
            await Reject<IOException>(() => add.Target.SaveAsync("stale resolution\n"));
            Check(File.ReadAllText(both.FilePath) == "external edit\n", "stale worktree write");
            var current = await GitConflicts.ReadAsync(both);
            var ready = await current.Target.SaveAsync("version A\n");
            var time = File.GetLastWriteTimeUtc(both.FilePath);
            File.WriteAllText(both.FilePath, "version B\n");
            File.SetLastWriteTimeUtc(both.FilePath, time);
            await Reject<IOException>(() => GitConflicts.StageAsync(both, ready));
            await GitConflicts.VerifyAsync(both);
            var fresh = await GitConflicts.ReadAsync(both);
            await repo.Git("add", "--", Added); // another Git client resolved this path
            await Reject<IOException>(() => GitConflicts.StageAsync(both, fresh.Target));
            await Reject<IOException>(() => GitConflicts.ReadAsync(both));
            Check(await repo.Git("show", ":" + Added) == "version B\n", "changed index overwritten");
            var remaining = await GitConflicts.ListAsync(repo.Root);
            Check(remaining.Single().RelativePath == Deleted, "unrelated conflicts changed");
        }
        finally
        {
            // Git loose objects have the read-only attribute on Windows.
            foreach (var file in work.EnumerateFiles("*", SearchOption.AllDirectories))
                if (file.IsReadOnly) file.IsReadOnly = false;
            work.Delete(true);
        }
    }

    private sealed class Repository(DirectoryInfo work)
    {
        public string Root { get; } = work.CreateSubdirectory("含空格 repo").FullName;
        private readonly string empty = work.CreateSubdirectory("empty").FullName;
        private readonly string config = Path.Join(work.FullName, "empty-config");
        public string PathOf(string name) => Path.Join(Root, name);

        public async Task CreateAsync()
        {
            File.WriteAllText(config, "");
            await Git("init", "-b", "main", "--template=" + empty, ".");
            await Git("config", "--local", "core.hooksPath", empty);
            await Git("config", "--local", "core.attributesFile", config);
            await Git("config", "--local", "core.autocrlf", "false");
            Directory.CreateDirectory(PathOf("src"));
            void Write(string name, string value) => File.WriteAllText(PathOf(name), value);
            async Task Commit(string label)
            {
                await Git("add", "--all");
                await Git("commit", "--no-gpg-sign", "-m", label);
            }
            Write(Main, Basis);
            Write(Deleted, "old\n");
            Write(Adjacent, "a\nb\n");
            await Commit("base");
            await Git("switch", "-c", "incoming");
            Write(Main, Remote);
            Write(Adjacent, "a\nchanged-b\n");
            File.Delete(PathOf(Deleted));
            Write(Added, "other\n");
            await Commit("incoming");
            await Git("switch", "main");
            Write(Main, Local);
            Write(Adjacent, "changed-a\nb\n");
            Write(Deleted, "retain\n");
            Write(Added, "local\n");
            await Commit("local");
            await Run(1, ["merge", "--no-commit", "--no-edit", "incoming"]);
        }

        public Task<string> Git(params string[] args) => Run(0, args);
        private async Task<string> Run(int exit, string[] args)
        {
            string exe = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe");
            var info = new ProcessStartInfo(File.Exists(exe) ? exe : "git.exe")
            {
                WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                info.Environment.Remove(key);
            info.Environment["GIT_CONFIG_GLOBAL"] = config;
            info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            info.Environment["GIT_TERMINAL_PROMPT"] = "0";
            foreach (var arg in new[] { "--no-pager", "--literal-pathspecs", "-c", "core.hooksPath=" + empty,
                "-c", "core.fsmonitor=false", "-c", "user.name=FluentDiff Test", "-c", "user.email=test@example.invalid" }.Concat(args))
                info.ArgumentList.Add(arg);
            using var proc = Process.Start(info) ?? throw new IOException("Failed to start Git for test");
            proc.StandardInput.Close();
            var output = proc.StandardOutput.ReadToEndAsync();
            var errors = proc.StandardError.ReadToEndAsync();
            try { await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
            finally { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            string error = await errors;
            Check(proc.ExitCode == exit, $"git {args[0]} returned {proc.ExitCode}. {error}");
            return await output;
        }
    }

    private static void Check(bool ok, string scenario)
    {
        if (!ok) throw new InvalidOperationException("Git conflict " + scenario);
    }

    private static async Task Reject<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new InvalidOperationException("Git conflict expected " + typeof(T).Name);
    }
}
