// Converts an indexed PNG into the CHARS assembly that dotnes reads.
// Included by scripts/png2chr.cs and linked into src/dotnes.tests.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

static class PngToChr
{
    const int TileSize = 8;
    const int BytesPerTile = 16;
    const int MaxColorIndex = 3;
    const int IndexedColorType = 3;

    static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// Returns a <c>.segment "CHARS"</c> assembly file for the tiles in <paramref name="png"/>.
    /// </summary>
    public static string ToAssembly(byte[] png)
    {
        byte[] chr = ToChr(png);
        var builder = new StringBuilder(".segment \"CHARS\"\n");
        foreach (byte[] plane in chr.Chunk(TileSize))
            builder.Append(".byte ").AppendJoin(',', plane.Select(b => $"${b:X2}")).Append('\n');
        return builder.ToString();
    }

    /// <summary>
    /// Returns the tiles in row-major order, 16 bytes per tile with the low bitplane first.
    /// </summary>
    public static byte[] ToChr(byte[] png)
    {
        var (width, height, colors, pixels) = ReadIndexedPixels(png);
        var chr = new byte[width / TileSize * (height / TileSize) * BytesPerTile];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte index = pixels[y * width + x];
                if (index > MaxColorIndex)
                    throw new InvalidDataException($"Pixel ({x}, {y}) uses palette index {index}. NES tiles can only use indices 0 to {MaxColorIndex}.");
                if (index >= colors)
                    throw new InvalidDataException($"Pixel ({x}, {y}) uses palette index {index}, but the palette only has {colors} entries.");

                int tile = y / TileSize * (width / TileSize) + x / TileSize;
                int row = tile * BytesPerTile + y % TileSize;
                int shift = TileSize - 1 - x % TileSize;
                chr[row] |= (byte)((index & 1) << shift);
                chr[row + TileSize] |= (byte)((index >> 1) << shift);
            }
        }
        return chr;
    }

    // The PNG is decoded here because image libraries can expand or reorder the palette,
    // and the stored indices are exactly what ends up in the bitplanes.
    static (int Width, int Height, int Colors, byte[] Pixels) ReadIndexedPixels(byte[] png)
    {
        if (!png.AsSpan().StartsWith(Signature))
            throw new InvalidDataException("The input is not a PNG file.");

        int width = 0, height = 0, bitDepth = 0, colors = 0;
        using var compressed = new MemoryStream();
        for (int offset = Signature.Length; ;)
        {
            if (png.Length - offset < 12)
                throw new InvalidDataException("The PNG file is truncated.");
            uint length = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset));
            if (length > png.Length - offset - 12)
                throw new InvalidDataException("The PNG file is truncated.");

            string type = Encoding.ASCII.GetString(png, offset + 4, 4);
            var data = png.AsSpan(offset + 8, (int)length);
            offset += (int)length + 12;

            if (type == "IHDR")
                (width, height, bitDepth) = ReadHeader(data);
            else if (width == 0)
                throw new InvalidDataException("The PNG file does not start with an IHDR chunk.");
            else if (type == "PLTE")
                colors = ReadPaletteSize(data, bitDepth);
            else if (type == "IDAT" && colors == 0)
                throw new InvalidDataException("The PNG file has no palette (PLTE chunk) before its image data.");
            else if (type == "IDAT")
                compressed.Write(data);
            else if (type == "IEND")
                break;
        }

        compressed.Position = 0;
        return (width, height, colors, Unpack(compressed, width, height, bitDepth));
    }

    // Only the number of entries matters here: the colors themselves do not end up in the tiles.
    static int ReadPaletteSize(ReadOnlySpan<byte> palette, int bitDepth)
    {
        int colors = palette.Length / 3, maxColors = 1 << bitDepth;
        if (colors == 0 || palette.Length % 3 != 0)
            throw new InvalidDataException("The PNG file has an invalid palette (PLTE chunk).");
        if (colors > maxColors)
            throw new InvalidDataException($"The PNG palette has {colors} entries, but a bit depth of {bitDepth} allows at most {maxColors}.");
        return colors;
    }

    static (int Width, int Height, int BitDepth) ReadHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length != 13)
            throw new InvalidDataException("The PNG file has an invalid IHDR chunk.");

        uint width = BinaryPrimitives.ReadUInt32BigEndian(header);
        uint height = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        int bitDepth = header[8], colorType = header[9], interlace = header[12];

        if (colorType != IndexedColorType)
            throw new InvalidDataException($"The PNG must be indexed (color type {IndexedColorType}), but it is {DescribeColorType(colorType)}. Save it with a palette of up to four colors.");
        if (bitDepth is not (1 or 2 or 4 or 8))
            throw new InvalidDataException($"The PNG has an unsupported bit depth of {bitDepth}.");
        if (interlace != 0)
            throw new InvalidDataException("Interlaced PNG files are not supported. Save it without interlacing.");
        if (width == 0 || height == 0 || width % TileSize != 0 || height % TileSize != 0)
            throw new InvalidDataException($"The image is {width}x{height}, but the width and height must be multiples of {TileSize}.");
        if ((long)width * height > Array.MaxLength)
            throw new InvalidDataException($"The image is too large ({width}x{height}).");

        return ((int)width, (int)height, bitDepth);
    }

    static string DescribeColorType(int colorType) => colorType switch
    {
        0 => "grayscale",
        2 => "RGB",
        4 => "grayscale with alpha",
        6 => "RGBA",
        _ => $"unknown color type {colorType}",
    };

    static byte[] Unpack(Stream compressed, int width, int height, int bitDepth)
    {
        int stride = (int)(((long)width * bitDepth + 7) / 8);
        var pixels = new byte[width * height];
        var previous = new byte[stride];
        var current = new byte[stride];
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        try
        {
            for (int y = 0; y < height; y++)
            {
                int filter = zlib.ReadByte();
                zlib.ReadExactly(current);
                Unfilter(filter, current, previous);
                for (int x = 0; x < width; x++)
                {
                    int bit = x * bitDepth;
                    int shift = 8 - bitDepth - bit % 8;
                    pixels[y * width + x] = (byte)(current[bit / 8] >> shift & (1 << bitDepth) - 1);
                }
                (previous, current) = (current, previous);
            }
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException("The PNG file does not contain enough image data.");
        }
        return pixels;
    }

    // Indexed images never use more than one byte per pixel, so "left" is always the previous byte.
    static void Unfilter(int filter, byte[] current, byte[] previous)
    {
        for (int i = 0; i < current.Length; i++)
        {
            int left = i > 0 ? current[i - 1] : 0;
            int up = previous[i];
            int upLeft = i > 0 ? previous[i - 1] : 0;
            current[i] += (byte)(filter switch
            {
                0 => 0,
                1 => left,
                2 => up,
                3 => (left + up) / 2,
                4 => Paeth(left, up, upLeft),
                _ => throw new InvalidDataException($"The PNG uses an unknown row filter ({filter})."),
            });
        }
    }

    static int Paeth(int left, int up, int upLeft)
    {
        int estimate = left + up - upLeft;
        int distanceLeft = Math.Abs(estimate - left);
        int distanceUp = Math.Abs(estimate - up);
        int distanceUpLeft = Math.Abs(estimate - upLeft);
        if (distanceLeft <= distanceUp && distanceLeft <= distanceUpLeft)
            return left;
        return distanceUp <= distanceUpLeft ? up : upLeft;
    }
}
