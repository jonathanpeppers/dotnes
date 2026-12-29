# Your first custom tile

This walkthrough replaces one tile in a new project with your own 8×8 design
and shows it on screen. You need the .NET 11 SDK and a text editor.

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
before starting; the generated project targets `net11.0`.

## 1. Create a project

```sh
dotnet new install dotnes.templates
mkdir mytile
cd mytile
dotnet new nes
```

The two files to edit are `Program.cs` (the code) and `chr_generic.s` (the tiles).

## 2. Draw the tile

Each pixel of a tile is a number from 0 to 3, which selects one of the four
colors in a palette. This is a small cat face, with `.` for 0:

```
1 . . . . . . 1
1 1 . . . . 1 1
1 1 1 1 1 1 1 1
1 3 2 1 1 3 2 1
1 3 2 1 1 3 2 1
1 1 1 2 2 1 1 1
. 1 1 1 1 1 1 .
. . 1 1 1 1 . .
```

## 3. Turn it into 16 bytes

The NES stores a tile as two *bitplanes* of 8 bytes, one byte per row from top
to bottom. The leftmost pixel is the highest bit (`$80`). A pixel's number is
its bit in plane 0, plus 2 times its bit in plane 1:

| Pixel | Plane 0 bit | Plane 1 bit |
|:---:|:---:|:---:|
| 0 | 0 | 0 |
| 1 | 1 | 0 |
| 2 | 0 | 1 |
| 3 | 1 | 1 |

For the cat face:

| Row | Pixels | Plane 0 | Plane 1 |
|:---:|:---:|:---:|:---:|
| 0 | `1......1` | `10000001` = `$81` | `00000000` = `$00` |
| 1 | `11....11` | `11000011` = `$C3` | `00000000` = `$00` |
| 2 | `11111111` | `11111111` = `$FF` | `00000000` = `$00` |
| 3 | `13211321` | `11011101` = `$DD` | `01100110` = `$66` |
| 4 | `13211321` | `11011101` = `$DD` | `01100110` = `$66` |
| 5 | `11122111` | `11100111` = `$E7` | `00011000` = `$18` |
| 6 | `.111111.` | `01111110` = `$7E` | `00000000` = `$00` |
| 7 | `..1111..` | `00111100` = `$3C` | `00000000` = `$00` |

## 4. Replace tile `$01`

In `chr_generic.s`, every two `.byte` lines are one tile: plane 0, then plane 1.
The first two lines are tile `$00`, the next two are tile `$01`, and so on.

Tile `$01` is a solid block that the template's text does not use. It is the
third and fourth `.byte` lines, so the file starts like this:

```assembly
.segment "CHARS"
.byte $00,$00,$00,$00,$00,$00,$00,$00
.byte $00,$00,$00,$00,$00,$00,$00,$00
.byte $00,$00,$00,$00,$00,$00,$00,$00
.byte $FF,$FF,$FF,$FF,$FF,$FF,$FF,$FF
```

Replace only the third and fourth `.byte` lines with the cat face. Do not add or
remove any `.byte` lines, because that would move every tile after them:

```assembly
.segment "CHARS"
.byte $00,$00,$00,$00,$00,$00,$00,$00
.byte $00,$00,$00,$00,$00,$00,$00,$00
.byte $81,$C3,$FF,$DD,$DD,$E7,$7E,$3C
.byte $00,$00,$00,$66,$66,$18,$00,$00
```

## 5. Show it on screen

Replace the contents of `Program.cs`:

```csharp
// palette 0: the color for each pixel number
pal_col(0, DarkBlue);   // 0: background
pal_col(1, Magenta);    // 1: face
pal_col(2, Yellow);     // 2: eyes and nose
pal_col(3, White);      // 3: eye highlights

// put tile $01 at column 15, row 14
vram_adr(NTADR_A(15, 14));
vram_put(0x01);

// turn on the screen
ppu_on_all();

while (true) ;
```

Then build and run it:

```sh
dotnet run
```

The cat face appears near the middle of a dark blue screen:

![A small cat face near the middle of a dark blue screen](custom-tile.png)

If MesenCE cannot launch, build the ROM with `dotnet build` and open
`bin/Debug/net11.0/mytile.nes` in another NES emulator.

## Make it your own

* **Change the drawing:** edit the grid, then work out the bytes again. The Nth
  byte on each of the two lines is the Nth row of the tile.
* **Change the colors:** use other colors in the `pal_col` calls. The bytes stay
  the same.
* **Use another tile:** tile `n` starts at `.byte` line `2 × n + 1`, counting
  from 1. The template's text uses tiles `$20` and up, where the tile number is
  the character's ASCII code.
