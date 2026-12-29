namespace FluentDiff.Core;

public sealed record CompareRules(string Name = "自定义",
    bool IgnoreTrailingWhitespace = false, bool IgnoreLineEndings = false,
    bool IgnoreCase = false, bool IgnoreWhitespace = false,
    string IgnorePattern = "", string Include = "", string Exclude = "")
{
    public TextOptions Apply(TextOptions source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source with
        {
            IgnoreTrailingWhitespace = IgnoreTrailingWhitespace,
            IgnoreLineEndings = IgnoreLineEndings,
            IgnoreCase = IgnoreCase,
            IgnoreWhitespace = IgnoreWhitespace,
            IgnorePattern = IgnorePattern
        };
    }

    public PathFilter CompileFilter()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 64 || Name.Trim() != Name || Name.Any(char.IsControl))
            throw new ArgumentException("规则名称须为 1 到 64 个字符，不能包含控制字符或首尾空白。");
        TextKeys.Compile(IgnorePattern, IgnoreCase);
        return new PathFilter(Include, Exclude);
    }

    // Project extensions adapted from FluentGit 2432653 ImportTemplateCatalog.
    // Do not hide trailing Markdown spaces or ignore case in source by default.
    public static IReadOnlyList<CompareRules> Presets { get; } = Array.AsReadOnly<CompareRules>([
        new("精确比较"),
        new("跨平台文本", IgnoreTrailingWhitespace: true, IgnoreLineEndings: true),
        new("嵌入式源码", IgnoreTrailingWhitespace: true, IgnoreLineEndings: true,
            Include: "*.c;*.h;*.cc;*.cpp;*.cxx;*.hpp;*.s;*.asm;*.inc;*.ld;*.icf;*.sct;*.cmd;*.uvprojx;*.uvproj;*.ewp;*.eww;*.ioc;*.ccxml;*.syscfg;*.cmake;CMakeLists.txt;Makefile",
            Exclude: ".git/;.svn/;.hg/;Objects/;Listings/;CMakeFiles/;*.bak"),
        new("文档", IgnoreLineEndings: true,
            Include: "*.md;*.markdown;*.txt;*.rst;*.adoc;*.html;*.htm",
            Exclude: ".git/;.svn/;.hg/;node_modules/;*.bak"),
        new("日志", IgnoreLineEndings: true,
            IgnorePattern: @"^\[?\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}(?:[.,]\d+)?\]?[ \t]*",
            Include: "*.log;*.txt")
    ]);
}
