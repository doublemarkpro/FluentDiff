namespace FluentDiff.Core;

// Adapted from FluentGit 2432653, SimpleProject.Detect / Classify. Detection
// spans both inputs. Only explicit intermediate files are eligible for hiding,
// never a subtree, a link, or a deliverable from a build directory.
internal sealed class ProjectClassifier
{
    private readonly SortedSet<string> _types = new(StringComparer.Ordinal);
    public string[] Types => [.. _types];

    private static bool InDirectory(string path, params ReadOnlySpan<string> directories)
    {
        foreach (var part in path.AsSpan().Split('/'))
        {
            if (part.End.Value == path.Length) break;
            foreach (var directory in directories)
                if (path.AsSpan()[part].Equals(directory, StringComparison.OrdinalIgnoreCase))
                    return true;
        }
        return false;
    }

    public void Detect(string path)
    {
        string? type = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".ewp" or ".eww" => "IAR",
            ".uvprojx" or ".uvproj" or ".uvmpw" => "Keil",
            ".ioc" or ".mxproject" => "STM32Cube",
            ".ccsproject" or ".projectspec" or ".ccxml" => "TI CCS",
            ".csproj" or ".slnx" or ".sln" or ".vcxproj" or ".fsproj" or ".vbproj" => "Visual Studio",
            ".py" or ".pyw" => "Python",
            _ => Path.GetFileName(path).ToLowerInvariant() switch
            {
                "package.json" => "Node.js",
                "pyproject.toml" or "requirements.txt" => "Python",
                "cmakelists.txt" => "CMake",
                _ => null
            }
        };
        if (type != null && !InDirectory(path, "node_modules", "__pycache__", ".venv", ".vs", "cmakefiles", ".metadata"))
            _types.Add(type);
    }

    public FileKind Classify(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        var ext = Path.GetExtension(name);
        if (name is ".env" or "id_rsa" or "id_ed25519" or ".npmrc" or ".pypirc" or "credentials" or
            "credentials.json" or "secrets.json" || name.StartsWith(".env.", StringComparison.Ordinal) ||
            ext is ".pem" or ".key" or ".p12" or ".pfx" or ".jks" or ".keystore" || InDirectory(path, ".ssh"))
            return FileKind.Sensitive;
        if (ext is ".bin" or ".hex" or ".s19" or ".srec" or ".uf2" or ".axf" or ".elf" or ".out" or ".mot" or ".ihx")
            return FileKind.Firmware;
        if (ext == ".map") return FileKind.Map;
        if (ext == ".log") return FileKind.Log;
        if (name is "cmakelists.txt" or "makefile" or "package.json" or "package-lock.json" or "tsconfig.json" or
            "pnpm-lock.yaml" or "yarn.lock" or "pyproject.toml" or "requirements.txt" or ".project" or ".cproject" ||
            ext is ".c" or ".cpp" or ".cc" or ".h" or ".hpp" or ".s" or ".asm" or ".inc" or ".icf" or ".ld" or
            ".sct" or ".ewp" or ".eww" or ".uvproj" or ".uvprojx" or ".uvmpw" or ".ioc" or ".mxproject" or
            ".ccsproject" or ".ccxml" or ".projectspec" or ".cmd" or ".gel" or ".syscfg" or ".cfg" or ".cla" or
            ".cs" or ".xaml" or ".csproj" or ".sln" or ".slnx" or ".vcxproj" or ".fsproj" or ".vbproj" or
            ".py" or ".pyw" or ".js" or ".ts" or ".jsx" or ".tsx" or ".vue" or ".html" or ".css" or ".rs" or ".java" or ".go")
            return FileKind.Project;

        if (_types.Contains("TI CCS") && (name is "ccsobjs.opt" or "subdir_rules.mk" or "subdir_vars.mk" ||
            ext == ".d_raw" || name.EndsWith("_linkinfo.xml", StringComparison.Ordinal)))
            return FileKind.Intermediate;
        if (ext == ".pyc" && _types.Contains("Python")) return FileKind.Intermediate;
        if (ext is ".o" or ".obj" or ".ilk" or ".pch" or ".crf" or ".tlog" or ".d" &&
            _types.Overlaps(["Keil", "IAR", "TI CCS", "STM32Cube", "CMake", "Visual Studio"]) &&
            (ext == ".o" || InDirectory(path, "Debug", "Release", "Objects", "obj", "CMakeFiles", "build")))
            return FileKind.Intermediate;
        return FileKind.Other;
    }
}
