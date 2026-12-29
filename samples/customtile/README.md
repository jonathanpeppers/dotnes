# Custom tile

This sample displays an 8×8 cat drawn directly in CHR ROM. It uses tile `$01`
from `chr_customtile.s`; the C# program selects four colors and writes that tile
to the nametable.

The project targets `net11.0`, so install the
[.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) before
building. From this directory, run:

```sh
dotnet run
```

If MesenCE cannot launch, build with `dotnet build` and open
`bin/Debug/net11.0/customtile.nes` in another NES emulator.

Each tile is 16 bytes: eight rows in plane 0 followed by eight rows in plane 1.
The leftmost pixel is the highest bit (`$80`); its value is the plane 0 bit plus
twice the plane 1 bit. For example, the cat's fourth row is `13211321`:

```text
Pixels:  1 3 2 1 1 3 2 1
Plane 0: 1 1 0 1 1 1 0 1 = $DD
Plane 1: 0 1 1 0 0 1 1 0 = $66
```

The screenshot shows the built sample:

![Custom cat tile displayed in the NES emulator](customtile.png)
