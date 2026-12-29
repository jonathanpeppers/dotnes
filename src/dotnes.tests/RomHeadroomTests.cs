using Xunit.Abstractions;

namespace dotnes.tests;

public class RomHeadroomTests
{
    const int HeaderSize = 16;
    const int VectorsSize = 6;

    readonly RecordingLogger _logger;

    public RomHeadroomTests(ITestOutputHelper output) => _logger = new RecordingLogger(new XUnitLogger(output));

    [Fact]
    public void ReportsExactCounts()
    {
        // Two short segments: each is padded to its own 8 KB bank, and the padding is not used data.
        byte[] rom = WriteHello(_logger, [Chars(3), Chars(5)], prgBanks: 2, chrBanks: 3);

        Assert.Equal(
        [
            "PRG ROM headroom: 1571 bytes used, 6 reserved for vectors, 31191 free of 32768",
            "CHR ROM headroom: 8 bytes used, 0 reserved, 24568 free of 24576",
        ], Headroom());

        int used = ProgramSize();
        Assert.Equal(HeaderSize + 32768 + 24576, rom.Length);
        Assert.All(rom[(HeaderSize + used)..(HeaderSize + 32768 - VectorsSize)], b => Assert.Equal(0, b));
    }

    [Fact]
    public void ChrRamReportsNoChrCapacity()
    {
        WriteHello(_logger, [], prgBanks: 2, chrBanks: 0);

        Assert.StartsWith("PRG ROM headroom: ", Assert.Single(Headroom()));
    }

    [Fact]
    public void DoesNotReportPrgHeadroomForMoreThanTwoBanks()
    {
        WriteHello(_logger, [Chars(3)], prgBanks: 4, chrBanks: 1);

        Assert.Equal(["CHR ROM headroom: 3 bytes used, 0 reserved, 8189 free of 8192"], Headroom());
    }

    [Fact]
    public void BankedLayoutReportsNothing()
    {
        WriteHello(_logger, [Chars(3)], prgBanks: 2, chrBanks: 1, mapper: 4, mmc3BankedLayout: true);

        Assert.Empty(Headroom());
    }

    [Fact]
    public void LoggingDoesNotChangeTheRom()
        => Assert.Equal(
            WriteHello(logger: null, [Chars(3)], prgBanks: 2, chrBanks: 1),
            WriteHello(_logger, [Chars(3)], prgBanks: 2, chrBanks: 1));

    string[] Headroom() => [.. _logger.Messages.Where(message => message.Contains("headroom"))];

    static int ProgramSize()
    {
        using var dll = Utilities.GetResource("hello.release.dll");
        using var transpiler = new Transpiler(dll, []);
        var program = transpiler.BuildProgram6502(out _, out _);
        program.ResolveAndRelaxBranches();
        return program.ToBytes().Length;
    }

    static AssemblyReader Chars(int count)
        => new(new StringReader(".segment \"CHARS\"\n.byte " + string.Join(",", Enumerable.Repeat("$FF", count)) + "\n"));

    static byte[] WriteHello(ILogger? logger, IList<AssemblyReader> assemblyFiles, int prgBanks, int chrBanks,
        int mapper = 0, bool mmc3BankedLayout = false)
    {
        using var dll = Utilities.GetResource("hello.release.dll");
        using var transpiler = new Transpiler(dll, assemblyFiles, logger,
            mapper: mapper, prgBanks: prgBanks, chrBanks: chrBanks, mmc3BankedLayout: mmc3BankedLayout);
        using var rom = new MemoryStream();
        transpiler.Write(rom);
        return rom.ToArray();
    }

    class RecordingLogger(ILogger inner) : ILogger
    {
        public List<string> Messages { get; } = [];

        public void WriteLine(IFormattable message)
        {
            Messages.Add(message.ToString()!);
            inner.WriteLine(message);
        }
    }
}
