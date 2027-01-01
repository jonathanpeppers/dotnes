using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace dotnes.tests;

public class PngToChrTests
{
    // Two tiles side by side: the left one only sets the low bitplane (index 1),
    // the right one mixes the high bitplane (index 2) with both bitplanes (index 3).
    static readonly string[] TwoTiles =
    [
        "10000001" + "22222222",
        "01000010" + "20000003",
        "00100100" + "20000003",
        "00011000" + "20000003",
        "00011000" + "20000003",
        "00100100" + "20000003",
        "01000010" + "20000003",
        "10000001" + "33333333",
    ];

    static readonly byte[] TwoTilesChr =
    [
        // Left tile: low bitplane, then high bitplane
        0x81, 0x42, 0x24, 0x18, 0x18, 0x24, 0x42, 0x81,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        // Right tile: low bitplane, then high bitplane
        0x00, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0xFF,
        0xFF, 0x81, 0x81, 0x81, 0x81, 0x81, 0x81, 0xFF,
    ];

    [Fact]
    public void ToAssembly_TwoTiles()
    {
        const string expected =
            ".segment \"CHARS\"\n" +
            ".byte $81,$42,$24,$18,$18,$24,$42,$81\n" +
            ".byte $00,$00,$00,$00,$00,$00,$00,$00\n" +
            ".byte $00,$01,$01,$01,$01,$01,$01,$FF\n" +
            ".byte $FF,$81,$81,$81,$81,$81,$81,$FF\n";

        Assert.Equal(expected, PngToChr.ToAssembly(CreatePng(TwoTiles)));
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(4, 0)]
    [InlineData(8, 0)]
    [InlineData(8, 1)]
    [InlineData(8, 2)]
    [InlineData(8, 3)]
    [InlineData(8, 4)]
    [InlineData(2, 4)]
    public void ToChr_BitDepthsAndRowFilters(int bitDepth, int filter) =>
        Assert.Equal(TwoTilesChr, PngToChr.ToChr(CreatePng(TwoTiles, bitDepth, filter)));

    [Fact]
    public void ToChr_OneBitPerPixel()
    {
        string[] rows = [.. TwoTiles.Select(r => r[..8])];
        Assert.Equal(TwoTilesChr[..16], PngToChr.ToChr(CreatePng(rows, bitDepth: 1)));
    }

    [Fact]
    public void ToChr_TilesAreInRowMajorOrder()
    {
        // 2x2 tiles, filled with index 0, 1, 2 and 3
        string[] rows =
        [
            .. Enumerable.Repeat("00000000" + "11111111", 8),
            .. Enumerable.Repeat("22222222" + "33333333", 8),
        ];
        byte[] chr = PngToChr.ToChr(CreatePng(rows));

        Assert.Equal(64, chr.Length);
        Assert.Equal(
            new byte[] { 0x00, 0x00, 0xFF, 0x00, 0x00, 0xFF, 0xFF, 0xFF },
            chr.Chunk(8).Select(plane => Assert.Single(plane.Distinct())));
    }

    [Fact]
    public void ToAssembly_IsUsableAsChrRom()
    {
        using var dll = Utilities.GetResource("hello.release.dll");
        using var chr = new AssemblyReader(new StringReader(PngToChr.ToAssembly(CreatePng(TwoTiles))));
        using var transpiler = new Transpiler(dll, [chr]);
        using var rom = new MemoryStream();
        transpiler.Write(rom);

        byte[] chrBank = rom.ToArray()[^NESWriter.CHR_ROM_BLOCK_SIZE..];
        Assert.Equal(TwoTilesChr, chrBank[..TwoTilesChr.Length]);
        Assert.All(chrBank[TwoTilesChr.Length..], b => Assert.Equal(0, b));
    }

    [Theory]
    [InlineData(0, "grayscale")]
    [InlineData(2, "RGB")]
    [InlineData(4, "grayscale with alpha")]
    [InlineData(6, "RGBA")]
    public void RejectsOtherColorTypes(byte colorType, string name) =>
        AssertRejected(CreatePng(TwoTiles, colorType: colorType), $"must be indexed (color type 3), but it is {name}.");

    [Fact]
    public void RejectsWidthThatIsNotAMultipleOfEight() =>
        AssertRejected(CreatePng([.. TwoTiles.Select(r => r[..12])]), "The image is 12x8");

    [Fact]
    public void RejectsHeightThatIsNotAMultipleOfEight() =>
        AssertRejected(CreatePng(TwoTiles[..7]), "The image is 16x7");

    [Fact]
    public void RejectsPaletteIndexAboveThree()
    {
        string[] rows = [.. TwoTiles];
        rows[2] = "0010010020400003";
        AssertRejected(CreatePng(rows, palette: new byte[5 * 3]), "Pixel (10, 2) uses palette index 4.");
    }

    [Fact]
    public void RejectsPixelOutsideThePalette() =>
        AssertRejected(CreatePng(TwoTiles, palette: new byte[3 * 3]), "Pixel (15, 1) uses palette index 3, but the palette only has 3 entries.");

    [Fact]
    public void RejectsMissingPalette() =>
        AssertRejected(CreatePng(TwoTiles, palette: []), "no palette");

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public void RejectsPaletteWithIncompleteEntries(int length) =>
        AssertRejected(CreatePng(TwoTiles, palette: new byte[length]), "invalid palette");

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(4, 16)]
    [InlineData(8, 256)]
    public void RejectsPaletteTooLargeForTheBitDepth(int bitDepth, int maxColors)
    {
        string[] rows = [.. Enumerable.Repeat("01100110", 8)];
        Assert.Equal(16, PngToChr.ToChr(CreatePng(rows, bitDepth, palette: new byte[maxColors * 3])).Length);
        AssertRejected(CreatePng(rows, bitDepth, palette: new byte[(maxColors + 1) * 3]),
            $"has {maxColors + 1} entries, but a bit depth of {bitDepth} allows at most {maxColors}.");
    }

    [Fact]
    public void RejectsInterlacedImages() =>
        AssertRejected(CreatePng(TwoTiles, interlace: 1), "Interlaced");

    [Fact]
    public void RejectsOtherFiles() =>
        AssertRejected("GIF89a"u8.ToArray(), "not a PNG");

    [Fact]
    public void RejectsTruncatedFiles() =>
        AssertRejected(CreatePng(TwoTiles)[..^20], "truncated");

    [Fact]
    public void RejectsMissingImageData() =>
        AssertRejected(CreatePng(TwoTiles, writtenRows: 5), "enough image data");

    static void AssertRejected(byte[] png, string message)
    {
        var ex = Assert.Throws<InvalidDataException>(() => PngToChr.ToAssembly(png));
        Assert.Contains(message, ex.Message);
    }

    // Each string is a row, each digit is the palette index of a pixel. An empty palette leaves the PLTE chunk out.
    static byte[] CreatePng(string[] rows, int bitDepth = 8, int filter = 0, byte colorType = 3, byte interlace = 0, int? writtenRows = null, byte[]? palette = null)
    {
        palette ??= bitDepth == 1 ? [0, 0, 0, 255, 255, 255] : [0, 0, 0, 85, 85, 85, 170, 170, 170, 255, 255, 255];
        int width = rows[0].Length;
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), rows.Length);
        header[8] = (byte)bitDepth;
        header[9] = colorType;
        header[12] = interlace;

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            var previous = new byte[(width * bitDepth + 7) / 8];
            foreach (string row in rows.Take(writtenRows ?? rows.Length))
            {
                var current = new byte[previous.Length];
                for (int x = 0; x < width; x++)
                    current[x * bitDepth / 8] |= (byte)(row[x] - '0' << 8 - bitDepth - x * bitDepth % 8);
                zlib.WriteByte((byte)filter);
                zlib.Write(Filter(filter, current, previous));
                previous = current;
            }
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(png, "IHDR", header);
        if (palette.Length > 0)
            WriteChunk(png, "PLTE", palette);
        // Split the image data, since PNG allows any number of consecutive IDAT chunks
        byte[] data = compressed.ToArray();
        WriteChunk(png, "IDAT", data[..(data.Length / 2)]);
        WriteChunk(png, "IDAT", data[(data.Length / 2)..]);
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    static byte[] Filter(int filter, byte[] current, byte[] previous)
    {
        var filtered = new byte[current.Length];
        for (int i = 0; i < current.Length; i++)
        {
            int a = i > 0 ? current[i - 1] : 0, b = previous[i], c = i > 0 ? previous[i - 1] : 0;
            int paeth = new[] { a, b, c }.MinBy(v => Math.Abs(a + b - c - v));
            filtered[i] = (byte)(current[i] - new[] { 0, a, b, (a + b) / 2, paeth }[filter]);
        }
        return filtered;
    }

    static void WriteChunk(Stream stream, string type, byte[] data)
    {
        byte[] body = [.. Encoding.ASCII.GetBytes(type), .. data];
        uint crc = uint.MaxValue;
        foreach (byte b in body)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
        }

        var number = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        stream.Write(number);
        stream.Write(body);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        stream.Write(number);
    }
}
