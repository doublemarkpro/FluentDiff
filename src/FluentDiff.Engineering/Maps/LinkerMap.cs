using System.Globalization;
using System.Security.Cryptography;
using FluentDiff.Core;
using System.Text.RegularExpressions;

namespace FluentDiff.Engineering;

// Adapted from FluentGit 2432653, LinkerMap.cs. No Git or budget dependencies.
// Both versions must supply a size table before we can infer any additions.
public enum MapGroup { Functions, Modules, Sections, Variables }
public sealed record MapDelta(string Name, long? Before, long? After)
{
    public long Change => (After ?? 0) - (Before ?? 0);
}

public sealed partial class LinkerMap
{
    private const long Limit = 64 * 1024 * 1024;
    private readonly Dictionary<string, long>[] _items = [new(), new(), new(), new()];
    public string Format { get; private set; } = "";
    public EngineeringMemory? Totals { get; private set; }
    public IReadOnlyDictionary<string, long> Items(MapGroup group) => _items[(int)group];

    public IEnumerable<MapDelta> Compare(LinkerMap? before, MapGroup group)
    {
        if (before == null) return [];
        var old = before._items[(int)group];
        var next = _items[(int)group];
        // Missing tables do not imply that all functions in a firmware disappeared.
        if (next.Count == 0 || old.Count == 0) return [];
        return next.Keys.Union(old.Keys).Select(name =>
            new MapDelta(name, old.TryGetValue(name, out long a) ? a : null,
                next.TryGetValue(name, out long b) ? b : null))
            .OrderByDescending(d => Math.Abs(d.Change)).ThenBy(d => d.Name, StringComparer.Ordinal);
    }

    public static async Task<LinkerMap> LoadAsync(string path, string? expectedSha256 = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        if (input.Length > Limit) throw new IOException("请选择不超过 64 MiB 的 MAP 文件。");
        var bytes = new byte[input.Length];
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            if (expectedSha256 != null && !Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("MAP 文件与给定的校验值不一致。");
            var text = DecodedText.Decode(bytes, TextCodec.Auto, "MAP 文件所在", token).Content;
            return Parse(Path.GetFileName(path), text, token);
        }, token).ConfigureAwait(false);
    }

    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(300));
    private static readonly Regex Gnu = Pattern(@"^(\s*)(\.\S+)\s+0x([0-9a-f]+)\s+0x([0-9a-f]+)(?:\s+(.+))?$");
    private static readonly Regex Region = Pattern(@"^\s*(\S+)\s+0x([0-9a-f]+)\s+0x([0-9a-f]+)(?:\s+\S+)?$");
    private static readonly Regex Load = Pattern(@"^load address 0x([0-9a-f]+)");
    private static readonly Regex IarSymbol = Pattern(@"^\s*(\S+)\s+0x(?<address>[0-9a-f']+)\s+0x([0-9a-f']+)\s+(?<kind>Code|Data)\s+(?:Gb|Lc|Wk)\s+(\S+)");
    private static readonly Regex IarRegion = Pattern(@"^\s*(\.\S+)\s+(?<kind>r[ow]\s+(?:code|data)|const|zero|data|uninit|inited)\s+0x(?<address>[0-9a-f']+)\s+0x([0-9a-f']+)\s+(\S+)");
    private static readonly Regex FunctionSection = Pattern(@"^\.(?:text[.$]|gnu\.linkonce\.t\.)(.+)$");
    private static readonly Regex VariableSection = Pattern(@"^\.(?:s?(?:data|bss)[.$]|gnu\.linkonce\.[db]\.)(.+)$");

    private static long Size(string value, bool hex = true) =>
        long.TryParse(value.Replace("'", ""), hex ? NumberStyles.HexNumber : NumberStyles.None, CultureInfo.InvariantCulture, out long n) &&
            n is >= 0 and <= 0x100000000 ? n : throw new InvalidDataException("MAP 中的地址或大小超出范围。");

    private static ulong Address(string value) =>
        ulong.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong n)
            ? n : throw new InvalidDataException("MAP 中的地址超出范围。");
    private void Add(MapGroup group, string key, long size)
    {
        var items = _items[(int)group];
        if (size > 0 && key.Length > 0) items[key] = checked(items.GetValueOrDefault(key) + size);
    }

    private static string Module(string path) => Path.GetFileName(path.Trim().Replace('\\', '/'));

    public static LinkerMap Parse(string file, string text, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (text.Length > Limit) throw new InvalidDataException("MAP 文本超出 64 MiB 文件支持范围。");
        try { return ParseReport(file, text.TrimStart('\uFEFF'), token); }
        catch (RegexMatchTimeoutException e) { throw new InvalidDataException("MAP 内容过于复杂，无法在限制时间内解析。", e); }
        catch (OverflowException e) { throw new InvalidDataException("MAP 中的地址或大小超出范围。", e); }
    }

    private static LinkerMap ParseReport(string file, string text, CancellationToken token)
    {
        var report = new LinkerMap { Totals = EngineeringMemory.Parse(file, text, token) };
        if (text.Contains("IAR Universal Linker", StringComparison.OrdinalIgnoreCase) &&
            text.Contains("MSP430", StringComparison.OrdinalIgnoreCase))
        {
            report.ReadXlink(text, token);
            if (report.Totals == null && report._items.All(t => t.Count == 0))
                throw new InvalidDataException("没有可识别的 MAP 用量或尺寸表。");
            return report;
        }
        bool gnu = text.Contains("Linker script and memory map", StringComparison.OrdinalIgnoreCase);
        bool memory = false, linked = false;
        string? pending = null;
        var keil = new ArmRegions();
        var banks = new Dictionary<string, (ulong Origin, ulong Length)>(StringComparer.OrdinalIgnoreCase);
        var allocations = new List<(ulong Start, ulong End)>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            line = line.TrimEnd();
            if (line.Length == 0 || line.Length > 16384) { pending = null; continue; }
            if (gnu)
            {
                if (line == "Memory Configuration") { memory = true; continue; }
                if (line == "Linker script and memory map")
                {
                    memory = false;
                    linked = true;
                    report.Format = "GNU ld";
                    continue;
                }
                if (memory && Region.Match(line) is { Success: true } bank && bank.Groups[1].Value != "*default*")
                    banks[bank.Groups[1].Value] = (Address(bank.Groups[2].Value), Address(bank.Groups[3].Value));
                if (!linked) continue;
                if (line == "Cross Reference Table") break;
                if (pending != null && line.TrimStart().StartsWith("0x", StringComparison.Ordinal)) line = pending + " " + line;
                pending = null;
                if (line.TrimStart().StartsWith('.') && !line.TrimStart().Any(char.IsWhiteSpace)) { pending = line; continue; }
                if (Gnu.Match(line) is not { Success: true } row) continue;
                var name = row.Groups[2].Value;
                if (name.StartsWith(".debug", StringComparison.Ordinal) || name is ".comment" or ".ARM.attributes") continue;
                long bytes = Size(row.Groups[4].Value);
                if (bytes == 0) continue;
                string tail = row.Groups[5].Value;
                if (row.Groups[1].Length == 0)
                {
                    report.Add(MapGroup.Sections, name, bytes);
                    void Allocate(string raw)
                    {
                        var start = Address(raw);
                        allocations.Add((start, checked(start + (ulong)bytes)));
                    }
                    Allocate(row.Groups[3].Value);
                    if (Load.Match(tail) is { Success: true } load && !name.StartsWith(".bss", StringComparison.Ordinal) &&
                        !name.StartsWith(".noinit", StringComparison.Ordinal) && name is not ".heap" and not ".stack")
                        Allocate(load.Groups[1].Value);
                }
                else if (tail.Length > 0)
                {
                    var module = Module(tail);
                    report.Add(MapGroup.Modules, module, bytes);
                    if (FunctionSection.Match(name) is { Success: true } function)
                        report.Add(MapGroup.Functions, function.Groups[1].Value + " · " + module, bytes);
                    else if (VariableSection.Match(name) is { Success: true } variable)
                        report.Add(MapGroup.Variables, variable.Groups[1].Value + " · " + module, bytes);
                }
                continue;
            }
            if (keil.Read(line, report)) continue;
            if (IarSymbol.Match(line) is { Success: true } entry)
            {
                report.Format = "IAR";
                string key = entry.Groups[1].Value + " · " + Module(entry.Groups[3].Value);
                long bytes = Size(entry.Groups[2].Value);
                if (entry.Groups["kind"].Value.Equals("Data", StringComparison.OrdinalIgnoreCase))
                    keil.Variable(key, Size(entry.Groups["address"].Value), bytes);
                else report.Add(MapGroup.Functions, key, bytes);
            }
            else if (IarRegion.Match(line) is { Success: true } block)
            {
                report.Format = "IAR";
                long bytes = Size(block.Groups[2].Value);
                report.Add(MapGroup.Sections, block.Groups[1].Value, bytes);
                if (block.Groups[3].Value != "-") report.Add(MapGroup.Modules, Module(block.Groups[3].Value), bytes);
                if (block.Groups["kind"].Value.ToLowerInvariant() is "rw data" or "zero" or "data" or "uninit" or "inited")
                    keil.Writable(block.Groups[1].Value, Size(block.Groups["address"].Value), bytes);
            }
        }
        if (report.Format == "Keil") keil.Finish(report);
        if (report.Format is "Keil" or "IAR") keil.AddVariables(report, token);
        if (report.Totals == null && banks.Count == 2 && banks.ContainsKey("FLASH") && banks.ContainsKey("RAM") && allocations.Count > 0)
        {
            // Distinct output sections may overlap. Count their union, and include
            // explicitly listed load addresses as well as execution addresses.
            var ordered = allocations.OrderBy(a => a.Start).ToArray();
            long Bytes(string bank)
            {
                var (origin, length) = banks[bank];
                ulong position = origin, sum = 0;
                foreach (var (start, end) in ordered)
                {
                    token.ThrowIfCancellationRequested();
                    if (start < origin || end - origin > length || end <= position) continue;
                    sum += end - Math.Max(start, position);
                    position = end;
                }
                return checked((long)sum);
            }
            // A truncated script, or ambiguous overlapping regions, cannot prove zero use.
            if (ordered.All(a => banks.Values.Count(b => a.Start >= b.Origin && a.End - b.Origin <= b.Length) == 1))
            {
                long flash = Bytes("FLASH"), ram = Bytes("RAM");
                if (flash > 0 && ram > 0) report.Totals = new(file, "GNU ld", flash, ram);
            }
        }
        if (banks.TryGetValue("FLASH", out var flashBank)) report.FlashCapacity = checked((long)flashBank.Length);
        if (banks.TryGetValue("RAM", out var ramBank)) report.RamCapacity = checked((long)ramBank.Length);
        if (report.Totals != null) report.Format = report.Totals.Format;
        if (report.Totals == null && report._items.All(t => t.Count == 0))
            throw new InvalidDataException("没有可识别的 MAP 用量或尺寸表。");
        return report;
    }
}
