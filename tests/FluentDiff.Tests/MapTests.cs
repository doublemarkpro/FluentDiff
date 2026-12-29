using System.Text;
using FluentDiff.Engineering;

namespace FluentDiff.Tests;

// Ported from FluentGit 2432653: MemoryAnalysisAcceptance, TraceAcceptance
// and EngineeringAcceptance. No repository, project budget, or device required.
public static class MapTests
{
    public static async Task RunAsync()
    {
        var scratch = Directory.CreateTempSubdirectory("FluentDiff-Map-");
        try
        {
            CheckSummaries();
            CheckXlink();
            await CheckLinkersAsync(scratch.FullName);
            await CheckSamplesAsync();
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static void CheckSummaries()
    {
        Check(EngineeringMemory.Parse("iar.map", "  3 456 bytes of readonly  code memory\n  54 bytes of readonly  data memory\n   15 bytes of readwrite data memory") is { Flash: 3510, Ram: 15 } &&
            EngineeringMemory.Parse("gnu.map", "  FLASH: 4 KB  32 KB 12%\nRAM: 12 B 4 KB 0.1%") is { Flash: 4096, Ram: 12 } &&
            EngineeringMemory.Parse("unknown.map", "Code=2") == null, "recognized IAR and GNU summaries, unknown format has no fabricated usage");
        Check(EngineeringMemory.Parse("zero.map", "FLASH: 0 B 32 KB\nRAM: 0 B 8 KB") is { Flash: 0, Ram: 0 },
            "an explicit zero is different from an absent summary");
    }

    private static void CheckXlink()
    {
        const string xlink = """
            # IAR Universal Linker V6                                              #
            # Target CPU = MSP430                                                  #
            #                            -Z(DATA)DATA16_I,DATA16_Z=1C00-1          #
            #                            CFF                                       #
            #                            -Z(DATA)CSTACK+_STACK_SIZE#                #
            #                            -P(CODE)CODE=C000-FF7F,10000-1FFFF        #
            #                            -Z(CODE)INTVEC=FF80-FFFF                  #
            #                            -Z(CODE)RESET=FFFE-FFFF                   #
              PROGRAM MODULE, NAME : app
            DATA20_N
              Relative segment, address: 1C00 - 1C1F (0x20 bytes), align: 0
                       LOCAL                   ADDRESS
                       sample                  1C00
                       alias                   1C00
            <CODE> 1 (was CODE)
              Relative segment, address: C000 - C023 (0x24 bytes), align: 1
                       ENTRY                   ADDRESS       REF BY
                       loop                    C000
                       other                   C000
                 * SEGMENTS IN ADDRESS ORDER *
            DATA16_AN        0100 - 0101       2   rel  0
            DATA20_N         1C00 - 1C1F      20   rel  1
            CSTACK           1CC0 - 1CFF      40   rel  1
            <CODE> 1         C000 - C023      24   rel  1
                 1 024 bytes of CODE  memory
                    96 bytes of DATA  memory (+ 2 absolute )
                    24 bytes of CONST memory
            """;
        var map = LinkerMap.Parse("app.map", xlink);
        Check(map.Totals is { Flash: 1048, Ram: 96 } && map is { RamCapacity: 256, FlashCapacity: 81920,
            LargestRamGap: 160, StackBytes: 64 }, "XLINK wrapped linker options, non-overlapping vector capacity and free RAM");
        Check(map.Items(MapGroup.Functions).Single().Value == 36 && map.Items(MapGroup.Variables).Single().Key == "sample · app" &&
            map.Items(MapGroup.Modules)["app"] == 68 && map.Items(MapGroup.Sections).Count == 3,
            "XLINK local and exported symbols, aliases counted once, absolute registers excluded");
        var incomplete = LinkerMap.Parse("app.map", xlink.Replace("96 bytes", "100 bytes"));
        Check(incomplete.LargestRamGap == null, "inconsistent RAM table never reports spare capacity");
    }

    private static async Task CheckLinkersAsync(string scratch)
    {
        const string gnu = """
            Discarded input sections
             .text.dead 0x00000000 0x20 bad.o
            Memory Configuration
            Name              Origin      Length      Attributes
            FLASH             0x08000000  0x00010000  xr
            RAM               0x20000000  0x00001000  rw
            Linker script and memory map
            .text             0x08000000  0x50
             .text.tick       0x08000000  0x18 app/board.o
             .text.process
                              0x08000018  0x38 app/board.o
            .data             0x20000000  0x10 load address 0x08000050
             .data.tick       0x20000000  0x10 app/board.o
            .bss              0x20000010  0x20
            """;
        var a = LinkerMap.Parse("v1.map", gnu);
        var b = LinkerMap.Parse("v2.map", gnu.Replace("0x18 app", "0x10 app").Replace(".text.process", ".text.receive"));
        Check(a.Totals is { Flash: 96, Ram: 48 } && a.Items(MapGroup.Sections)[".text"] == 80 &&
            a.Items(MapGroup.Modules)["board.o"] == 96, "GNU execution/load memory and packed object contributions");
        var changes = b.Compare(a, MapGroup.Functions).ToArray();
        Check(changes.Length == 3 && changes.Any(c => c.Name.StartsWith("tick") && c.Change == -8) &&
              changes.Any(c => c.Before == null && c.Change == 56) && changes.Any(c => c.After == null && c.Change == -56),
            "function sections include additions, removals and signed growth, excluding discarded sections");
        var keil = LinkerMap.Parse("firmware.map", """
                    convert         0x08000401   Thumb Code   44   adc.o(i.convert)
                    0x08000400 0x08000400 0x0000002c Code RO 911 i.convert adc.o
                    0x20000400 0x00000004 Data RW 920 .data adc.o
                    Total RW Size (RW Data + ZI Data)   560 (0.55kB)
                    Total ROM Size (Code + RO Data + RW Data) 16384 (16.00kB)
            """);
        Check(keil.Items(MapGroup.Functions)["convert · adc.o"] == 44 && keil.Items(MapGroup.Modules)["adc.o"] == 48 &&
            keil.Totals is { Flash: 16384, Ram: 560 }, "Keil map symbols, sections, ROM/RW totals");
        const string arm = """
            Component: ARM Compiler 5.06 Tool: armlink
            Image Symbol Table
                lookup    0x08000000   Data  12  a.o(.constdata)
                sample    0x20000000   Data   4  a.o(.data)
                scratch   0x20000004   Data  12  b.o(.bss)
                alias     0x20000004   Data  12  b.o(.bss)
                Stack_Mem 0x20000010   Data  16  start.o(STACK)
            Memory Map of the image
              Load Region LR_IROM1 (Base: 0x08000000, Size: 0x00000020, Max: 0x00000100, ABSOLUTE)
                Execution Region ER_IROM1 (Exec base: 0x08000000, Load base: 0x08000000, Size: 0x0000001c, Max: 0x00000100, ABSOLUTE)
                0x08000000 0x08000000 0x0000000c Data RO 1 .constdata a.o
                Execution Region RW_IRAM1 (Exec base: 0x20000000, Load base: 0x0800001c, Size: 0x00000020, Max: 0x00000080, ABSOLUTE)
                0x20000000 0x0800001c 0x00000004 Data RW 2 .data a.o
                0x20000004     -      0x0000000c Zero RW 3 .bss b.o
                0x20000010     -      0x00000010 Zero RW 4 STACK start.o
                Total RO  Size (Code + RO Data)               28 (  0.03kB)
                Total RW  Size (RW Data + ZI Data)            32 (  0.03kB)
                Total ROM Size (Code + RO Data + RW Data)     32 (  0.03kB)
            """;
        var app = LinkerMap.Parse("app.map", arm.ReplaceLineEndings("\r\n"));
        Check(app.Totals is { Flash: 32, Ram: 32 } && app is { FlashCapacity: 256, RamCapacity: 128,
            LargestRamGap: 96, StackBytes: 16 } && app.Layout.Count == 3 && app.Layout[2].First == 0x20000020 &&
            app.Layout[2].Last == 0x2000007f, "armlink padded totals, load vs execution addresses and unused RAM");
        Check(app.Items(MapGroup.Variables).Count == 2 && app.Items(MapGroup.Variables)["scratch · b.o"] == 12 &&
            app.Items(MapGroup.Modules)["b.o"] == 12 && app.Items(MapGroup.Sections)[".bss"] == 12,
            "Keil zero-init sections with dash load address count once, excluding ROM, aliases and stack from variables");
        var packed = LinkerMap.Parse("packed.map", arm.Replace("0x00000100, ABSOLUTE)", "0x00000100, ABSOLUTE, COMPRESSED[0x0000001e])")
            .Replace("RW Data)     32", "RW Data)     30").Replace("RW  Size", "RW\tSize"));
        Check(packed.Totals is { Flash: 30, Ram: 32 } && packed.Layout[0].Bytes == 30 && packed.FlashCapacity == 256,
            "Keil compressed ROM uses actual stored length without reducing RAM");
        var uncertain = LinkerMap.Parse("partial.map", arm.Replace("0x00000100,", "0xffffffff,")
            .Replace("0x00000020, Max: 0x00000080", "0x00000010, Max: 0x00000080"));
        Check(uncertain.FlashCapacity == null && uncertain.RamCapacity == null && uncertain.LargestRamGap == null,
            "Keil unknown maximum and mismatched execution size do not invent available memory");
        var iar = LinkerMap.Parse("app.map", """
                 .text    ro code  0x0800'00c0  0x50 main.o [1]
                 .data    inited   0x2000'0000  0x18 main.o [1]
                 inspect  0x0800'00c1 0x32 Code Gb main.o [1]
                 80 bytes of readonly code memory
                 0 bytes of readonly data memory
                 24 bytes of readwrite data memory
            """);
        Check(iar.Items(MapGroup.Functions)["inspect · main.o"] == 50 && iar.Items(MapGroup.Modules)["main.o"] == 104 &&
            iar.Totals is { Flash: 80, Ram: 24 }, "IAR hexadecimal symbols and decimal summary");
        var summary = LinkerMap.Parse("summary.map", "Program Size: Code=200 RO-data=2 RW-data=4 ZI-data=5");
        Check(!summary.Compare(keil, MapGroup.Functions).Any(), "missing table never fabricates removed functions");
        var file = Path.Combine(scratch, "firmware.map");
        await File.WriteAllTextAsync(file, gnu);
        await ExpectAsync<InvalidDataException>(() => LinkerMap.LoadAsync(file, new string('0', 64)));
        await ExpectAsync<OperationCanceledException>(() => LinkerMap.LoadAsync(file, token: new(true)));
        await File.WriteAllTextAsync(file, "unsupported text data");
        await ExpectAsync<InvalidDataException>(() => LinkerMap.LoadAsync(file));

        Check(!keil.Compare(summary, MapGroup.Functions).Any() &&
            !keil.Compare(null, MapGroup.Functions).Any() && summary.StackBytes == null,
            "absent group must not manufacture additions or a zero stack");
        var noRam = LinkerMap.Parse("partial.map", gnu[..gnu.IndexOf("\n.data", StringComparison.Ordinal)]);
        Check(noRam.Totals == null && noRam.Items(MapGroup.Functions).Count == 2,
            "GNU partial section tables remain useful without invented totals");
        Check(a.Items(MapGroup.Variables)["tick · board.o"] == 16, "GNU .data input section symbols");

        var data = LinkerMap.Parse("variables.map", """
              .data    inited   0x2000'0000  0x18 main.o [1]
              counter  0x2000'0000 0x04 Data Gb main.o [1]
              alias    0x2000'0000 0x04 Data Gb main.o [1]
              mask     0x0800'0000 0x02 Data Lc main.o [1]
            """);
        Check(data.Totals == null && data.Items(MapGroup.Variables).Single().Value == 4,
            "IAR named writable storage counted once without read-only constants");

        const string translated = "采样  0x08000401 Thumb Code 44 传感器.o(i.read)";
        var cp936 = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        foreach (var encoding in new[] { cp936, new UTF8Encoding(false, true), Encoding.Unicode, Encoding.BigEndianUnicode })
        {
            await File.WriteAllTextAsync(file, translated, encoding);
            var decoded = await LinkerMap.LoadAsync(file);
            Check(decoded.Items(MapGroup.Functions)["采样 · 传感器.o"] == 44, $"Unicode names in {encoding.WebName}");
        }
        await File.WriteAllBytesAsync(file, [0xEF, 0xBB, 0xBF, 0xFF]);
        await ExpectAsync<InvalidDataException>(() => LinkerMap.LoadAsync(file));
        using (var large = File.Create(file)) large.SetLength(64L * 1024 * 1024 + 1);
        await ExpectAsync<IOException>(() => LinkerMap.LoadAsync(file));
    }

    private static async Task CheckSamplesAsync()
    {
        // Locate the source checkout from the test assembly, independent of the caller's cwd.
        var root = new FileInfo(typeof(MapTests).Assembly.Location).Directory;
        while (root != null && !File.Exists(Path.Combine(root.FullName, "FluentDiff.slnx"))) root = root.Parent;
        if (root == null) throw new DirectoryNotFoundException("FluentDiff.slnx not found above test output.");
        string Sample(string version) => Path.Combine(root.FullName, "src", "FluentDiff", "Samples",
            "Sensor_v" + version, "Release", "Sensor.map");
        var old = await LinkerMap.LoadAsync(Sample("1.8"));
        var current = await LinkerMap.LoadAsync(Sample("1.9"));
        Check(old.Totals is { Flash: 29280, Ram: 2144 } && current.Totals is { Flash: 29600, Ram: 2208 },
            "Sensor examples preserve the original program sizes");
        foreach (var map in new[] { old, current })
        {
            Check(map is { FlashCapacity: 131072, RamCapacity: 20480, StackBytes: 1024 } &&
                map.Items(MapGroup.Functions).Values.Sum() == map.Items(MapGroup.Sections)[".text"] &&
                map.Items(MapGroup.Modules).Values.Sum() == map.Items(MapGroup.Sections).Values.Sum() &&
                map.Items(MapGroup.Variables).Values.Sum() + map.StackBytes == map.Totals!.Ram,
                "all sample tables reconcile");
        }
        foreach (var group in Enum.GetValues<MapGroup>())
            Check(current.Compare(old, group).Any(delta => delta.Change != 0), $"{group} demonstrates a real change");
        var functions = current.Compare(old, MapGroup.Functions).ToArray();
        Check(functions.Any(d => d.Name == "calibrate · calibrate.o" && d.Before == null) &&
            functions.Any(d => d.Name == "legacy_init · legacy.o" && d.After == null) &&
            functions.Sum(d => d.Change) == 320, "new and removed Sensor functions");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"MAP regression: {message}");
    }

    private static async Task ExpectAsync<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
