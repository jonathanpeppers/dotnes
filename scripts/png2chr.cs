#!/usr/bin/env dotnet
// Usage: dotnet run scripts/png2chr.cs -- <tiles.png> <output.s>
// Converts an indexed PNG (palette indices 0-3, width and height multiples of 8)
// into a .segment "CHARS" assembly file for a dotnes project.
// Requires: .NET 11+
#:include PngToChr.cs

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: dotnet run scripts/png2chr.cs -- <tiles.png> <output.s>");
    return 1;
}

try
{
    string assembly = PngToChr.ToAssembly(File.ReadAllBytes(args[0]));
    File.WriteAllText(args[1], assembly);
    Console.WriteLine($"Wrote {args[1]}");
    return 0;
}
catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"error: {args[0]}: {ex.Message}");
    return 1;
}
