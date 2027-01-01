# .NES ("dot" NES)

<img height="128" src="assets/Transparent/dotnes-ms.png" alt="dot NES logo" />

.NET for the NES game console!

![Gif of NES Emulator launching from VS Code](assets/vscode.gif)

## Samples

| | |
|:---:|:---:|
| **shoot2** ⬇️ | **pong** ⬇️ |
| ![shoot2](samples/shoot2/shoot2.gif) | ![pong](samples/pong/pong.gif) |
| **climber** ⬇️ | **procgen** ⬇️ |
| ![climber](samples/climber/climber.gif) | ![procgen](samples/procgen/procgen.gif) |
| **snake** ⬇️ | **siegegame** ⬇️ |
| ![snake](samples/snake/snake.gif) | ![siegegame](samples/siegegame/siegegame.gif) |
| **metasprites** ⬇️ | **animation** ⬇️ |
| ![metasprites](samples/metasprites/metasprites.gif) | ![animation](samples/animation/animation.gif) |
| **scoreboard** ⬇️ | **bigsprites** ⬇️ |
| ![scoreboard](samples/scoreboard/scoreboard.gif) | ![bigsprites](samples/bigsprites/bigsprites.gif) |
| **sprites** ⬇️ | **horizscroll** ⬇️ |
| ![sprites](samples/sprites/sprites.gif) | ![horizscroll](samples/horizscroll/horizscroll.gif) |
| **vertscroll** ⬇️ | **scroll** ⬇️ |
| ![vertscroll](samples/vertscroll/vertscroll.gif) | ![scroll](samples/scroll/scroll.gif) |
| **fade** ⬇️ | **slideshow** ⬇️ |
| ![fade](samples/fade/fade.gif) | ![slideshow](samples/slideshow/slideshow.gif) |
| **monobitmap** ⬇️ | **music** ⬇️ |
| ![monobitmap](samples/monobitmap/monobitmap.gif) | ![music](samples/music/music.gif) |
| **fami** ⬇️ | **conio** ⬇️ |
| ![fami](samples/fami/fami.gif) | ![conio](samples/conio/conio.gif) |
| **metacursor** ⬇️ | **metatrigger** ⬇️ |
| ![metacursor](samples/metacursor/metacursor.gif) | ![metatrigger](samples/metatrigger/metatrigger.gif) |
| **horizmask** ⬇️ | **statusbar** ⬇️ |
| ![horizmask](samples/horizmask/horizmask.gif) | ![statusbar](samples/statusbar/statusbar.gif) |
| **peekpoke** ⬇️ | **irq** ⬇️ |
| ![peekpoke](samples/peekpoke/peekpoke.gif) | ![irq](samples/irq/irq.gif) |
| **rletitle** ⬇️ | **attributetable** ⬇️ |
| ![rletitle](samples/rletitle/rletitle.png) | ![attributetable](samples/attributetable/attributetable.png) |
| **tileset1** ⬇️ | **hello** ⬇️ |
| ![tileset1](samples/tileset1/tileset1.png) | ![hello](samples/hello/hello.png) |
| **tint** ⬇️ | **flicker** ⬇️ |
| ![tint](samples/tint/tint.png) | ![flicker](samples/flicker/flicker.gif) |

> See the [samples/](samples/) folder for all sample projects. Generate images with `dotnet run scripts/record-all-samples.cs`.

You can test the samples by using `dotnet run` inside `samples/` to choose a sample, or use `dotnet run --device samplename` to run one directly.

## Contributing

PRs of any kind are welcome! If you have a question, feel free to:

* [File an Issue](https://github.com/jonathanpeppers/dotnes/issues)
* [Open a Discussion](https://github.com/jonathanpeppers/dotnes/discussions)
* [Join the Discord](https://discord.gg/xcYmpC5EPF)

Thanks!

## Getting Started

Simply install the template:

```sh
dotnet new install dotnes.templates
```

Create a project:

```sh
dotnet new nes
```

Or use the project template in Visual Studio:

![Screenshot of the NES project template in Visual Studio](assets/vs-template.png)

Build and run it as you would a console app:

```sh
dotnet run
```

Of course, you can also just open the project in Visual Studio and hit F5.

> Note that Ctrl+F5 currently works better in C# Dev Kit in VS Code.

Check out the video for a full demo:

[![Check out the video](https://img.youtube.com/vi/m4TU5PJ8WtY/maxresdefault.jpg)](https://youtu.be/m4TU5PJ8WtY)

## MSBuild Properties

.NES exposes several MSBuild properties for configuring your ROM (mapper, mirroring,
PRG/CHR bank counts, diagnostic logging, and more). See
[docs/msbuild-properties.md](docs/msbuild-properties.md) for the full reference.

Tools that need a 6502 object model without writing a ROM can use the
[in-memory compilation API](docs/compilation-api.md).
Standard .NET test projects can reference `dotnes` directly to use that API
without ROM build settings or NES-only analyzers; see
[desktop test projects](docs/compilation-api.md#reference-from-a-desktop-test-project).

## Native runtime integration

Use native assembly callbacks and opt into exclusive PPU/OAM ownership without
depending on private runtime addresses. See [docs/native-runtime.md](docs/native-runtime.md)
for callback registration, extern symbol compatibility, and interrupt responsibilities.

## Anatomy of an NES application

"Hello World" looks something like:

```csharp
// set palette colors
pal_col(0, DarkBlue);
pal_col(1, Magenta);
pal_col(2, LightGray);
pal_col(3, White);

// write text to name table
vram_adr(NTADR_A(2, 2));            // set address
vram_write("Hello, world!");         // write bytes to video RAM

// enable PPU rendering (turn on screen)
ppu_on_all();

// infinite loop
while (true) ;
```

This looks very much like ["Hello World" in
C](https://8bitworkshop.com/v3.10.0/?platform=nes&file=hello.c), taking
advantage of the latest C# features in 2023.

By default the APIs like `pal_col`, etc. are provided by an implicit
`global using static NESLib;` and color constants like `DarkBlue` by
`global using static NESColor;`. All code is written within a single
`Program.cs`.

Additionally, a `chr_generic.s` file is included as your game's "artwork" (lol?):

```assembly
.segment "CHARS"
.byte $00,$00,$00,$00,$00,$00,$00,$00
...
.byte $B4,$8C,$FC,$3C,$98,$C0,$00,$00
;;
```

This table of data is used to render sprites, text, etc.

To use your own art, draw it as an indexed PNG and convert it from a clone of
this repository:

```bash
dotnet run scripts/png2chr.cs -- tiles.png chr_generic.s
```

The width and height must be multiples of 8, and pixels can only use palette
indices 0 to 3. Tiles are numbered from left to right, then top to bottom.

## Music

.NES also supports NES music playback via the APU. The `samples/music` project
plays "The Easy Winners" by Scott Joplin using pulse and triangle channels:

```csharp
ushort[] note_table = [ 4304, 4062, 3834, ... ];
set_music_pulse_table(note_table);

ushort[] tri_table = [ 2138, 2018, 1905, ... ];
set_music_triangle_table(tri_table);

byte[] music1 = [ 0x2a, 0x1e, 0x95, ... ];

apu_init();
start_music(music1);

while (true)
{
    ppu_wait_nmi();
    music_tick();
}
```

For more details, see [docs/music-sample.md](docs/music-sample.md).

## Metasprites

The `samples/metasprites` project demonstrates runtime arrays, for loops, random
numbers, and metasprites — combining multiple hardware sprites into larger
sprites:

```csharp
byte[] metasprite = [
    0, 0, 0xD8, 0,   // top-left
    0, 8, 0xD9, 0,   // bottom-left
    8, 0, 0xDA, 0,   // top-right
    8, 8, 0xDB, 0,   // bottom-right
    128               // terminator
];

byte[] actor_x = new byte[16];
byte[] actor_y = new byte[16];

byte i = 0;
while (i < 16)
{
    actor_x[i] = rand8();
    actor_y[i] = rand8();
    i = (byte)(i + 1);
}

while (true)
{
    using (var oam = new OamScope())
    {
        i = 0;
        while (i < 16)
        {
            oam.meta_spr(actor_x[i], actor_y[i], metasprite);
            i = (byte)(i + 1);
        }
    }
    ppu_wait_frame();
}
```

`OamScope` clears the OAM buffer, tracks the sprite offset for each
`spr`/`meta_spr` call, and hides any unused sprites when the `using` block ends.

## Scope

The types of things I wanted to get working initially:

* An object model for writing NES binaries
* Building a project should produce a `*.nes` binary, that is byte-for-byte
  identical to a program written in C.
* "Hello World" runs
* Byte arrays, and a more advanced sample like `attributetable` run
* Local variables work in some form
* Project template, MSBuild support, IDE support
* Music playback via the NES APU (see `samples/music`)
* Metasprites, for loops, runtime arrays, and `rand8()` (see `samples/metasprites`)

Fixed RAM `byte[]` arrays can be passed to static helpers without copying their
contents. Helpers can read and write the caller's array, including passing the
same array to nested helpers or to multiple parameters. For example:

```csharp
byte[] actors = new byte[8];
actors[3] = 75;
Update(actors, 3);
while (true) ;

static void Update(byte[] actors, byte index)
{
    actors[index]++;
}
```

This uses the existing fixed-allocation model, not managed allocation or GC.
Array-reference returns, `ref` array parameters, and helper parameters with
other array element types or ranks are not supported. Array indexes and scalar
arguments in this byte-array path are byte-sized. Scalar parameters and returns
are limited to primitive `byte`, `sbyte`, and `bool` (or `void` returns), not
byte-backed enums. Captured/by-reference array-helper contexts are not supported.
An alias must keep the same
array identity, including at conditional joins. Same-identity branches preserve
their evaluation order; differing or unproven merged identities are diagnosed.
Mixing RAM
arrays and read-only ROM tables in one helper call is also diagnosed, including
through local and static-field aliases, rather than treating a ROM table as
writable RAM. Existing ROM-only helper calls keep their previous behavior.
That legacy path does not gain the new RAM-helper signature or mutability
validation: writes through ROM parameters and unsupported legacy scalar/captured
call shapes remain outside this contract.
Fixed static-field aliases can share an allocation established by the caller;
capturing a helper's parameter-frame pointer in a static alias is not supported.
These aliases must be initialized on every path before use, including through
helper calls; a future or conditional-only assignment is not an initialization proof.
Allocations shared this way are reserved once in persistent RAM before method
emission, so helper ordering and reuse of other local frames do not change them.
Supported conditional scalar operands use the shared expression pipeline before
array operand capture. This fixed-array ABI does not expand scalar operator
support; any remaining unlowered merged operand is diagnosed rather than guessed
from an adjacent load.

Down the road, I might think about support for:

* Methods
* Structs
* Multiple files
* Some subset of useful BCL methods

## How it works

For lack of a better word, .NES is a "transpiler" that takes
[MSIL](https://en.wikipedia.org/wiki/MSIL) and transforms it directly into a
working [6502 microprocessor](http://www.6502.org/) binary that can run in your
favorite NES emulator. If you think about .NET's Just-In-Time (JIT) compiler or
the various an Ahead-Of-Time (AOT) compilers, .NES is doing something similiar:
taking MSIL and turning it into runnable machine code.

To understand further, let's look at the MSIL of a `pal_col` method call:

```msil
// pal_col(0, DarkBlue);
IL_0000: ldc.i4.0
IL_0001: ldc.i4.2
IL_0002: call void [neslib]NES.NESLib::pal_col(uint8, uint8)
```

In 6502 assembly, this would look something like:

```assembly
A900          LDA #$00
20A285        JSR pusha
A902          LDA #$02
203E82        JSR _pal_col
```

You can see how one might envision using [System.Reflection.Metadata][srm] to
iterate over the contents of a .NET assembly and generate [6502
instructions][6502-instructions] -- that's how this whole idea was born!

Note that the method `NESLib.pal_col()` has no actual C# implementation. In
fact! there is *only* a reference assembly even shipped in .NES:

```powershell
> 7z l dotnes.0.2.0-alpha.nupkg
   Date      Time    Attr         Size   Compressed  Name
------------------- ----- ------------ ------------  ------------------------
2023-09-14 14:37:38 .....         8192         3169  ref\net11.0\neslib.dll
```

If you decompile `neslib.dll`, no code is inside:

```csharp
// Warning! This assembly is marked as a 'reference assembly', which means that it only contains metadata and no executable code.
// neslib, Version=0.1.0.0, Culture=neutral, PublicKeyToken=null
// NES.NESLib
public static void pal_col(byte index, byte color) => throw null;
```

When generating `*.nes` binaries, .NES simply does a lookup for `pal_col` to
"jump" to the appropriate subroutine to call it.

.NES also emits the assembly instructions for the actual `pal_col` subroutine. 
The implementation uses an object model that represents 6502 instructions:

```csharp
/*
* 823E	8517          	STA TEMP                      ; _pal_col
* 8240	209285        	JSR popa                      
* 8243	291F          	AND #$1F                      
* 8245	AA            	TAX                           
* 8246	A517          	LDA TEMP                      
* 8248	9DC001        	STA $01C0,x                   
* 824B	E607          	INC PAL_UPDATE                
* 824D	60            	RTS
*/
// Uses Block and Instruction objects from the 6502 object model:
var block = new Block("_pal_col");
block.Emit(STA_zpg(TEMP))
     .Emit(JSR(popa))
     .Emit(AND(0x1F))
     .Emit(TAX())
     .Emit(LDA_zpg(TEMP))
     .Emit(STA_abs_X(PAL_BUF))
     .Emit(INC_zpg(PAL_UPDATE))
     .Emit(RTS());
```

[srm]: https://learn.microsoft.com/dotnet/api/system.reflection.metadata
[6502-instructions]: https://www.masswerk.at/6502/6502_instruction_set.html

## Limitations

This is a hobby project, so there are around 42 C# sample programs that are known to work. But to
get an idea of what is not available:

* No runtime
* No BCL
* No objects or GC
* No debugger
* Strings are ASCII
* Integer storage is limited to the [supported byte/word numeric model](docs/numeric-model.md);
  unrestricted 32-bit local arithmetic is not supported.

What we *do* have is a way to express an NES program in a single `Program.cs`.

## Links

To learn more about NES development, I found the following useful:

* [8bitworkshop](https://8bitworkshop.com)
* [NES 6502 Programming Tutorial](https://www.vbforums.com/showthread.php?858389-NES-6502-Programming-Tutorial-Part-1-Getting-Started)
* [INES File Format](https://wiki.nesdev.org/w/index.php/INES)
* [6502 Instruction Set][6502-instructions]
* [HxD Hex Editor](https://mh-nexus.de/en/hxd/)
