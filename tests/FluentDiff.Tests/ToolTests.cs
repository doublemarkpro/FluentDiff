using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using FluentDiff.Core;

namespace FluentDiff.Tests;

public static class ToolTests
{
    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        var scratch = Directory.CreateTempSubdirectory("FluentDiff-Tools-");
        try
        {
            var executables = await BuildRecorderAsync(scratch);
            var recorder = Path.Combine(executables, "Recorder.exe");
            string Alias(string name)
            {
                var dest = Path.Combine(executables, name);
                File.Copy(recorder, dest);
                return dest;
            }

            // These are all copies of our recorder. Detection never launches a real app.
            var code = Alias("Code.exe");
            var merge = Alias("WinMergeU.exe");
            var compare = Alias("BCompare.exe");
            var editor = Alias("notepad++.exe");
            var left = scratch.CreateSubdirectory("左 文件夹").FullName;
            var right = scratch.CreateSubdirectory("右 文件夹").FullName;
            var first = Path.Combine(left, "--diff 中文 & (1); %PATH% [test].txt");
            var second = Path.Combine(right, "@参数 # 2.txt");
            await File.WriteAllTextAsync(first, "left");
            await File.WriteAllTextAsync(second, "right");

            var profile = Path.Combine(scratch.FullName, "temporary profile");
            Check(ToolSettings.Load(profile) == new ToolSettings() && !Directory.Exists(profile),
                "loading defaults does not write settings");
            var saved = new ToolSettings(editor, merge);
            saved.Save(profile);
            Check(ToolSettings.Load(profile) == saved, "save and reload isolated paths");
            Expect<InvalidOperationException>(() => new ToolSettings(editor, editor).Save(profile));
            Check(ToolSettings.Load(profile) == saved, "invalid edits leave the prior choice untouched");
            new ToolSettings().Save(profile);
            Check(ToolSettings.Load(profile) == new ToolSettings(), "restore automatic choices");
            await File.WriteAllTextAsync(Path.Combine(profile, "external-tools.json"), "{");
            Expect<InvalidDataException>(() => ToolSettings.Load(profile));

            var detected = ExternalTools.Detect();
            Check(detected.All(t => Path.IsPathFullyQualified(t.Executable) && File.Exists(t.Executable)) &&
                  detected.Select(t => t.Executable).Distinct(StringComparer.OrdinalIgnoreCase).Count() == detected.Count,
                "detect existing, distinct executables only");
            Expect<ArgumentException>(() => ExternalTools.Editor("Recorder.exe", first));
            Expect<ArgumentException>(() => ExternalTools.Editor($"\"{recorder}\" --extra", first));
            Expect<InvalidOperationException>(() => ExternalTools.Editor(Alias("editor.cmd"), first));
            Expect<InvalidOperationException>(() => ExternalTools.Editor(Alias("cmd.exe"), first));
            Expect<InvalidOperationException>(() => ExternalTools.Editor(@"\\server\share\editor.exe", first));
            Expect<InvalidOperationException>(() => ExternalTools.Editor(merge, first));
            Expect<InvalidOperationException>(() => ExternalTools.Compare(editor, first, second, false));
            Expect<InvalidOperationException>(() => ExternalTools.Compare(code, left, right, true));
            Expect<IOException>(() => ExternalTools.Editor(editor, left));
            Expect<IOException>(() => ExternalTools.Editor(editor, Path.Combine(left, "absent.txt")));
            Expect<IOException>(() => ExternalTools.Compare(merge, first, right, false));
            Expect<ArgumentException>(() => ExternalTools.Editor(editor, "--version"));
            Expect<ArgumentException>(() => ExternalTools.Editor(editor, first + "\n--extra"));
            Expect<ArgumentException>(() => ExternalTools.Editor(editor, first + ":stream"));
            Expect<ArgumentException>(() => ExternalTools.Editor(editor, @"\\.\NUL"));
            var gone = Alias("gone.exe");
            ExternalTools.Describe(gone);
            File.Delete(gone);
            Expect<FileNotFoundException>(() => ExternalTools.Editor(gone, first));

            string recorded = Path.Combine(executables, "arguments.json");
            Check(!File.Exists(recorded), "preparing settings does not launch a tool");
            async Task VerifyAsync(ProcessStartInfo info, params string[] expected)
            {
                Check(!info.UseShellExecute && info.Arguments.Length == 0 && info.WorkingDirectory == executables &&
                    info.ArgumentList.SequenceEqual(expected) && Path.GetDirectoryName(info.FileName) == executables,
                    "independent absolute arguments and recorder-only launches");
                using var process = Process.Start(info) ?? throw new Exception("Could not start recorder.");
                await process.WaitForExitAsync();
                Check(process.ExitCode == 0 &&
                    JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(recorded))!.SequenceEqual(expected),
                    "real Windows argv is identical");
                File.Delete(recorded);
            }

            await VerifyAsync(ExternalTools.Editor(editor, first), first);
            await VerifyAsync(ExternalTools.Editor(code, second), second);
            await VerifyAsync(ExternalTools.Compare(merge, first, second, false), first, second);
            await VerifyAsync(ExternalTools.Compare(compare, left, right, true), left, right);
            await VerifyAsync(ExternalTools.Compare(code, second, first, false), "--diff", second, first);
            await VerifyAsync(ExternalTools.Compare(recorder, second, first, false), second, first);
            Check(await File.ReadAllTextAsync(first) == "left" && await File.ReadAllTextAsync(second) == "right",
                "source files are unchanged");
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task<string> BuildRecorderAsync(DirectoryInfo scratch)
    {
        // No NuGet source, packages or third-party programs. The test only needs
        // the same .NET 11 SDK already used to compile FluentDiff.
        var folder = scratch.CreateSubdirectory("test editor 中文").FullName;
        var output = Path.Combine(folder, "out");
        await File.WriteAllTextAsync(Path.Combine(folder, "Recorder.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <OutputType>Exe</OutputType>
                <NuGetAudit>false</NuGetAudit>
                <RestoreSources>$(MSBuildProjectDirectory)</RestoreSources>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(folder, "Program.cs"), """
            using System;
            using System.IO;
            using System.Text.Json;
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "arguments.json"), JsonSerializer.Serialize(args));
            """);
        var host = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));
        if (!File.Exists(host)) host = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        var start = new ProcessStartInfo(host)
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "build", "Recorder.csproj", "--nologo", "--verbosity", "quiet", "--output", output }
        };
        using var process = Process.Start(start) ?? throw new Exception("Could not start the SDK.");
        await process.WaitForExitAsync();
        Check(process.ExitCode == 0, "temporary recorder compilation");
        return output;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("External tool regression: " + message);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
