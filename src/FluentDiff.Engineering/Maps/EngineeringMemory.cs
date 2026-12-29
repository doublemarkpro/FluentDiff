using System.Globalization;
using System.Text.RegularExpressions;

namespace FluentDiff.Engineering;

// Adapted from FluentGit 2432653, EngineeringCatalog.cs, EngineeringMemory.
// Only recognize linker summaries with known units. Flash and RAM are estimates for
// load and execution regions, not the on-disk length of a BIN/HEX or the device size.
public sealed record EngineeringMemory(string MapFile, string Format, long Flash, long Ram)
{
    public static EngineeringMemory? Parse(string file, string contents) => Parse(file, contents, default);

    internal static EngineeringMemory? Parse(string file, string contents, CancellationToken token)
    {
        static long? Value(string text) => long.TryParse(text.Replace(",", "").Replace(" ", ""),
            NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) && bytes <= long.MaxValue / 4 ? bytes : null;
        Match Find(string pattern)
        {
            token.ThrowIfCancellationRequested();
            return Regex.Match(contents, pattern, RegexOptions.IgnoreCase |
                RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromSeconds(1));
        }
        // armlink pads RW to the width of ROM. Its ROM total also accounts for compressed RW data.
        long? ArmTotal(string kind) => Value(Find(@"^[ \t]*Total[ \t]+" + kind +
            @"[ \t]+Size[ \t]*\([^)\r\n]+\)[ \t]+([0-9]+)(?=[ \t]*(?:\(|\r?$))").Groups[1].Value);
        if (ArmTotal("ROM") is long armRom && ArmTotal("RW") is long armRam)
            return new(file, "Keil", armRom, armRam);
        var keil = Find(@"Program Size:\s*Code=(\d+)\s+RO-data=(\d+)\s+RW-data=(\d+)\s+ZI-data=(\d+)");
        if (keil.Success && Value(keil.Groups[1].Value) is long code && Value(keil.Groups[2].Value) is long ro &&
            Value(keil.Groups[3].Value) is long rw && Value(keil.Groups[4].Value) is long zi)
            return new(file, "Keil", code + ro + rw, rw + zi);

        long? Iar(string kind) => Value(Find(@"^[ \t]*([0-9][0-9, ]*)[ \t]+bytes?[ \t]+of[ \t]+" + kind +
            @"[ \t]+memory\b").Groups[1].Value);
        if (Iar(@"readonly[ \t]+code") is long rom && Iar(@"readonly[ \t]+data") is long constants &&
            Iar(@"readwrite[ \t]+data") is long data)
            return new(file, "IAR", rom + constants, data);

        if (contents.Contains("IAR Universal Linker", StringComparison.OrdinalIgnoreCase) &&
            contents.Contains("MSP430", StringComparison.OrdinalIgnoreCase) &&
            Iar("CODE") is long program && Iar("CONST") is long constant && Iar("DATA") is long xram)
            return new(file, "IAR XLINK · MSP430", program + constant, xram);

        long? Region(string name)
        {
            var row = Find(@"^[ \t]*" + name + @":[ \t]+(\d+)[ \t]+(B|KB|MB)[ \t]+\d+[ \t]+(?:B|KB|MB)\b");
            if (!row.Success || Value(row.Groups[1].Value) is not long amount || amount > long.MaxValue / 1048576) return null;
            return amount * (row.Groups[2].Value.ToUpperInvariant() switch { "KB" => 1024, "MB" => 1048576, _ => 1 });
        }
        return Region("FLASH") is long flash && Region("RAM") is long ram ? new(file, "GNU ld", flash, ram) : null;
    }
}
