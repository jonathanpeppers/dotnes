# 8bitworkshop NES Samples — dotnes Compatibility Analysis

> Source: https://github.com/sehugg/8bitworkshop/tree/master/presets/nes
>
> Analysis based on dotnes transpiler capabilities and the `NESLib.cs` API surface.
>
> Existing dotnes samples: `hello`, `hellofs`, `staticsprite`, `movingsprite`, `attributetable`, `flicker`, `metasprites`, `music`, `lols`, `tint`, `scroll`, `rletitle`, `tileset1`, `sprites`, `metacursor`, `metatrigger`, `statusbar`, `vrambuffer`, `horizscroll`, `horizmask`, `fami`, `climber`, `nestedloop`

---

## ✅ Already Implemented

### hello.c
- **Description:** Sets palette colors, writes "HELLO, WORLD!" to the nametable, and enables PPU rendering.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `hello`, `hellofs`
- **Missing Features:** None — uses `pal_col`, `vram_adr`, `vram_write`, `ppu_on_all`, `while(true)`.

### attributes.c
- **Description:** Fills the nametable with a tile pattern and copies an attribute table to VRAM to demonstrate palette selection per 16×16 region.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `attributetable`
- **Missing Features:** None — uses `pal_bg`, `vram_adr`, `vram_fill`, `vram_write`, `ppu_on_all`.

### flicker.c
- **Description:** Demonstrates sprite flickering by cycling through more metasprites than the 64-sprite hardware limit, using `oam_meta_spr_pal` and `oam_off`.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `flicker`
- **Missing Features:** None — uses `pal_all`, `oam_clear`, `oam_meta_spr_pal`, `oam_hide_rest`, `oam_off`, `ppu_wait_nmi`, `ppu_on_all`, `rand()`. All APIs are implemented.

### metasprites.c
- **Description:** Displays 16 bouncing 2×2 metasprites using `oam_meta_spr`.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `metasprites`
- **Missing Features:** None — all required APIs (`oam_meta_spr`, `oam_hide_rest`, `pal_all`, `oam_clear`, `ppu_on_all`, `ppu_wait_frame`, `rand`) are available.

### music.c
- **Description:** A custom music player that directly programs APU registers using `apu.h` macros to play "The Easy Winners" by Scott Joplin.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `music` (uses dotnes's own music engine with `start_music`, `music_tick`, `set_music_pulse_table`, `set_music_triangle_table`)
- **Missing Features:** The 8bitworkshop version uses direct APU register macros (`APU_PULSE_DECAY`, `APU_TRIANGLE_LENGTH`, etc.) which dotnes does not support, but dotnes has its own equivalent music system.

### tint.c
- **Description:** Demonstrates PPU tint and monochrome bits via controller input and `ppu_mask()`.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `tint`
- **Missing Features:** None — uses `pal_all`, `oam_clear`, `vram_adr`, `vram_write`, `vram_fill`, `ppu_on_all`, `pad_poll`, `ppu_mask`, and `MASK.*` constants.

### scroll.c
- **Description:** Demonstrates vertical scrolling by writing text to two nametables and smoothly scrolling between them.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `scroll`
- **Missing Features:** None — uses `pal_col`, `vram_adr`, `vram_write`, `NTADR_A`, `NTADR_C`, `ppu_on_all`, `ppu_wait_nmi`, `scroll`. The C# version uses byte arithmetic to bounce within 0-239 range.

### rletitle.c
- **Description:** Unpacks RLE-compressed nametable data and fades in using `pal_bright`.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `rletitle`
- **Missing Features:** None — uses `ppu_off`, `pal_bg`, `pal_bright`, `vram_adr`, `vram_unrle`, `ppu_on_all`, `ppu_wait_frame`. User-defined functions inlined.

### tileset1.c
- **Description:** Loads a custom CHR tileset into CHR RAM and displays text using custom tile mapping.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `tileset1`
- **Missing Features:** None — uses `pal_bg`, `vram_adr`, `vram_write`, `ppu_on_all`. The CHR RAM approach is replaced with CHR ROM containing the same tileset data, padded so ASCII codes map directly to tile indices.

### sprites.c
- **Description:** Animates 32 hardware sprites moving around the screen with random velocities, wrapping at screen edges.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `sprites`
- **Missing Features:** None — uses `pal_all`, `oam_clear`, `oam_spr`, `oam_hide_rest`, `ppu_on_all`, `ppu_wait_frame`, `rand8()`. Reduced from 64 to 32 actors due to NES zero-page memory constraints.

### metacursor.c
- **Description:** Reads controller input to move metasprites, demonstrating `pad_poll` for two players.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `metacursor`
- **Simplifications:**
  - Reduced from 16 to 8 actors (zero-page memory limits)
  - Uses single metasprite for all actors (no animation frame cycling, which requires array-of-pointers)
  - Removed boundary checks (`actor_x[i] > 0`, `actor_x[i] < 240`) — actors wrap around screen edges
  - Inlined `setup_graphics()` into main body
  - Expanded C macros to byte array literals
  - Used `0x40` constant instead of `OAM_FLIP_H`

### metatrigger.c
- **Description:** Similar to metacursor but uses `pad_trigger()` and `pad_state()` for input, plus `pal_bright()` for brightness control.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `metatrigger`
- **Simplifications:**
  - Reduced from 16 to 8 actors (zero-page memory limits)
  - Uses single metasprite for all actors (no animation frame cycling)
  - Removed OAM buffer attribute manipulation
  - Inlined all setup code into main body

### statusbar.c
- **Description:** Demonstrates a split-screen status bar by using sprite 0 hit detection and the `split()` function for horizontal scrolling.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `statusbar`
- **Simplifications:**
  - `put_str()` inlined (user methods don't support parameters yet); `scroll_demo()` extracted as local function
  - `strlen()` replaced by `string.Length` (implicit via `vram_write(string)`)
  - Scroll range reduced from 0–479 to 0–255 (byte range, single nametable width)
  - Vertical mirroring configured via `<NESMirroring>Vertical</NESMirroring>` MSBuild property
- **New Features Added:**
  - `split()` transpiler support (6502 subroutine + IL handler)
  - `<NESMirroring>` MSBuild property for nametable mirroring (iNES Flags6 bit 0)

### vrambuffer.c
- **Description:** Demonstrates the VRAM update buffer system for writing to VRAM during rendering, with scrolling and `sprintf`.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `vrambuffer`
- **Simplifications:**
  - User-defined function (`scroll_demo`) inlined into main body
  - `sprintf()`/`memset()` replaced with fixed string literal
  - Uses `vrambuf_put(NTADR_A(x,y), "string")` instead of `vrambuf_put(addr, str, len)`
  - Simplified scroll demo: writes text lines vertically and stops (no bi-directional scrolling)
- **New Features Added:**
  - `vrambuf_clear()` and `vrambuf_put()` 6502 subroutines (VRAM update buffer at $0100)
  - `set_vram_update(ushort)` overload for raw address parameter
  - `NT_UPD_HORZ`, `NT_UPD_VERT`, `NT_UPD_EOF` constants in NESLib

### horizscroll.c
- **Description:** Horizontal scrolling with vrambuf-based offscreen nametable updates, metatiles, and split-screen status bar.
- **Status:** ✅ Already Implemented (simplified)
- **dotnes sample:** `horizscroll`
- **Notes:** Simplified port demonstrating horizontal scrolling with `split()`, `vrambuf`, and vertical mirroring. Uses byte scroll counter (0-255). Full column generation with metatiles would require additional features (16-bit locals, shift opcodes, byte array vrambuf_put).
- **New Features Added:**
  - `ldarg` opcodes for user functions with byte parameters
  - `pushax` support for 16-bit argument passing
  - `incsp1`/`addysp` stack cleanup subroutines
  - `_ushortInAX` tracking for proper ushort argument pushing

### horizmask.c
- **Description:** Horizontal scrolling with random building generation using vertical VRAM writes to populate offscreen columns.
- **Status:** ✅ Already Implemented (simplified)
- **dotnes sample:** `horizmask`
- **Notes:** Port with simplified building generation (no attribute table updates or `nt2attraddr`). Uses `vrambuf_put` byte array overload for vertical column writes, runtime `NTADR_A`/`NTADR_B` with runtime first argument, and `Bge_s`/`Brtrue`/`Brfalse` (long-form) branch opcodes.
- **New Features Added:**
  - `vrambuf_put(ushort, byte[], byte)` overload for vertical sequential VRAM writes
  - Runtime division by power-of-2 (emits LSR A instructions)
  - `NTADR_A`/`B` with runtime first argument (x) support
  - `Bge_s` (branch if >=), `Brtrue`/`Brfalse` long-form with JMP trampoline
  - `updbuf` and `VRAMBUF_VERT` constants in NESLib

### fami.c
- **Description:** Demonstrates the FamiTone2 library for music and sound effects, with controller-triggered SFX.
- **Status:** ✅ Implemented
- **dotnes sample:** `fami`
- **Features:** Full ca65-compatible assembler (`Ca65Assembler`), extern `.s` file linking via `static extern`, FamiTone2 music/SFX driver, `nmi_set_callback`, `famitone_init`, `sfx_init`, `music_play`, `sfx_play`, controller-triggered sound effects.
- **New Features Added:**
  - ca65 assembler with conditional assembly, expression evaluation (&&, ||, !), all 6502 addressing modes
  - Extern assembly linking (`static extern void func()` → `JSR _func`)
  - `famitone_init(string)`, `sfx_init(string)`, `nmi_set_callback(string)` NESLib stubs
  - `music_play(byte)`, `music_pause(bool)`, `music_stop()` NESLib methods that call the linked driver
  - `sfx_play(byte, byte)` via an extern declaration
  - Block relocations and internal labels for music data cross-references

### bcd.c
- **Description:** Binary-Coded Decimal addition utility function.
- **Status:** ✅ Implemented as built-in
- **Used by:** `climber.c`, `shoot2.c`
- **Implementation:** `bcd_add(ushort, ushort)` is a built-in NESLib function backed by a 6502 subroutine. The algorithm is implemented directly in assembly (no need to transpile the C bitwise operations). Users call `score = bcd_add(score, 1)` in C#.

---

## 🔴 Complex (Major Features Needed)

### aputest.c
- **Description:** Generates random APU sounds and prints parameters to screen, showing channel status with vrambuf.
- **Status:** 🔴 Complex
- **Note:** Uses `apu.c` for APU initialization — already covered by dotnes's built-in `apu_init()` subroutine. `vrambuf` module, `pad_trigger()`/`pad_state()`, and `for` loops are now available.
- **Missing Features:**
  - Direct APU register macros (`APU_PULSE_DECAY`, `APU_PULSE_SWEEP`, `APU_TRIANGLE_LENGTH`, `APU_NOISE_DECAY`, `APU_ENABLE`)
  - `APU.status` — direct hardware register reading
  - `sprintf()` — no string formatting
  - Global arrays of structs, `const` struct arrays
- **Implemented:** `typedef struct` now maps to C# `struct` with `byte`/`ushort` fields, fixed-size arrays via `fixed byte buf[N]` (Option A, requires `unsafe`) or `[InlineArray(N)]` (Option B). See `StructsTests` for examples.

### ppuhello.c
- **Description:** Directly programs PPU registers (`PPU.control`, `PPU.mask`, `PPU.vram.address`, `PPU.vram.data`) to display text — no neslib used.
- **Status:** ✅ Implemented
- **Implementation:** Uses `poke()` for PPU register writes, `waitvsync()` for vblank wait, PPU register constants (`PPU_CTRL`, `PPU_MASK`, `PPU_ADDR`, `PPU_DATA`, `PPU_SCROLL`)
- **Sample:** `samples/ppuhello/`

### bankswitch.c
- **Description:** Demonstrates MMC3 mapper bank switching for PRG and CHR ROM banks using `POKE` to mapper registers.
- **Status:** 🔴 Complex
- **Missing Features:**
  - MMC3 mapper support (`NES_MAPPER 4`)
  - `POKE()` to mapper registers ($8000, $8001, $A000) — dotnes `poke()` exists but mapper registers are untested
  - `#pragma rodata-name` / `#pragma code-name` — CC65 segment directives for placing code/data in specific banks
  - Multiple PRG/CHR bank configuration (`NES_PRG_BANKS 4`, `NES_CHR_BANKS 8`)
  - User-defined functions in specific code banks
  - `strlen()` standard library
  - `#include <peekpoke.h>` CC65 header

### monobitmap.c
- **Description:** Creates a monochrome framebuffer using CHR RAM with UxROM mapper, pixel-level drawing, and split-screen bank switching.
- **Status:** ✅ Implemented (simplified)
- **Implementation:** Uses UxROM mapper (`NES_MAPPER 2`) with CHR RAM (`NES_CHR_BANKS 0`), custom tile patterns uploaded to pattern RAM at runtime via `vram_write()`, monochrome display with `poke()` for direct PPU register manipulation.
- **Sample:** `samples/monobitmap/`
- **Note:** Simplified port — demonstrates UxROM + CHR RAM + PPU poke() without the original's inline assembly delay loops, `vram_read()` with pointers, or `abs()` function.

### conio.c
- **Description:** Uses CC65's conio (console I/O) library to draw borders and text — completely CC65-specific.
- **Status:** ✅ Implemented (simplified)
- **Implementation:** Replaces CC65 conio functions with NES VRAM equivalents: `pal_col` for bgcolor, `vram_fill` for clrscr/chline, `vram_adr`+`vram_inc` for cvlinexy, `vram_write` for cprintf, `pad_poll` for joy_read.
- **Sample:** `samples/conio/`
- **Note:** See `docs/conio-missing-features.md` for CC65 features not available in dotnes (format strings, cursor tracking, box-drawing characters).

### crypto.c
- **Description:** A complex cryptographic/puzzle game with extensive game logic, AI, and state management.
- **Status:** 🔴 Complex
- **Missing Features:**
  - Extremely large codebase (100+ KB) with dozens of functions
  - `typedef struct` and struct instances — basic struct field access works (including `fixed`-buffer and `[InlineArray(N)]` fields), but pointers to structs are not yet supported
  - Extensive use of pointers, arrays of structs, bitfields
  - `static` variables, `const` arrays
  - Multiple user-defined functions with complex control flow
  - Far exceeds dotnes's current single-top-level-statement model

### climber.c
- **Description:** A full platform game with random level generation, enemy AI, scrolling, FamiTone2 music, and collision detection.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `climber`
- **Note:** Uses SoA (structure-of-arrays) instead of structs with bitfields. All game state is local to avoid Roslyn display class closures. Static helper functions for pure computations.
- **Features used:** `vrambuf_put`, `vrambuf_flush`, `Array.Fill`, `pad_poll`, `oam_meta_spr_pal`, `oam_spr`, `oam_hide_rest`, `rand8`, `bcd_add`, `pal_bright`, `scroll`, `delay`, modulo `%`, bit shifts `>>` `<<`, 16-bit arithmetic (multiply, add, shift), runtime-vs-runtime comparison, long-form branches, branch relaxation, FamiTone2 music/SFX via `static extern`

### transtable.c
- **Description:** Custom CHR tileset loaded into CHR RAM with `#pragma charmap` translation tables for text display.
- **Status:** 🔴 Complex
- **Missing Features:**
  - CHR RAM support (`NES_CHR_BANKS 0`) — dotnes only supports CHR ROM
  - `#pragma charmap` / character translation tables — no equivalent in C#
  - `#pragma data-name` — CC65 segment directives
  - Large `const byte[]` tileset data (768 bytes) loaded via `vram_write`
  - `strlen()` standard library function
  - User-defined function (`put_str`)

### irq.c
- **Description:** Multiple screen splits using MMC3 mapper IRQs to change X scroll at different scanlines, creating a wavy effect.
- **Status:** 🔴 Complex
- **Missing Features:**
  - MMC3 mapper support (`NES_MAPPER 4`)
  - `__asm__` inline assembly (`cli` instruction, mapper strobe macros)
  - `__A__` — access to 6502 A register from C
  - `__fastcall__` calling convention for callback
  - `PPU.scroll` — direct PPU register struct access
  - `POKE()` to mapper registers ($A000, $A001, $C000, $C001, $E000, $E001)
  - `word` (16-bit) arrays with 128 elements
  - `set_ppu_ctrl_var()` / `get_ppu_ctrl_var()` — declared but not transpiler-supported
  - `ppu_wait_frame()` — declared but may lack transpiler support
  - User-defined functions with `__fastcall__` attribute

### shoot2.c
- **Description:** A shoot-em-up game with CHR RAM, sprite shifting, formation AI, and custom sound effects.
- **Status:** ✅ Already Implemented
- **dotnes sample:** `shoot2`
- **Note:** Uses UxROM mapper 2 with CHR RAM. Tileset data (sprite + background tiles) uploaded to PPU at runtime via `vram_write()`. APU sound effects implemented as user-defined functions using `poke()` for direct register access. Uses structure-of-arrays for bullets, enemies, stars, and explosions.
- **Simplifications:**
  - Inline assembly (`asm()` for star animation) replaced with sprite-based parallax stars
  - `typedef struct` replaced with structure-of-arrays pattern (parallel byte arrays)
  - Formation AI simplified to random spawn with variable speed
  - Score tracked with digit tile indices instead of `bcd_add()`
  - Reduced entity counts for zero-page memory constraints (4 bullets, 6 enemies, 8 stars, 3 explosions)

### siegegame.c
- **Description:** A two-player surround/Tron-style game with AI, nametable collision detection, and attract mode.
- **Status:** 🔴 Complex
- **Note:** `vrambuf` module, `delay()`, and `for` loops are now available.
- **Missing Features:**
  - CC65 joystick library (`joystick.h`): `joy_install`, `joy_read`, `JOY_1`, `JOY_START_MASK`, etc.
  - `vram_read()` — for nametable collision detection
  - `typedef struct` with bitfields (`Player`)
  - `strlen()` standard library
  - `#include <nes.h>`, `#include <joystick.h>` — CC65 headers
  - 20+ user-defined functions
  - Complex game state management, AI logic

---

## Summary

| Status | Count | Samples |
|--------|-------|---------|
| ✅ Already Implemented | 23 | hello, attributes, flicker, metasprites, music, tint, scroll, rletitle, tileset1, sprites, metacursor, metatrigger, statusbar, vrambuffer, horizscroll, horizmask, bcd, fami, monobitmap, irq, siegegame, shoot2, conio |
| 🔴 Complex | 6 | aputest, ppuhello, bankswitch, crypto, climber, transtable |

> **Note:** `apu.c` and `vrambuf.c` are library files (not demos). `apu.c` is covered by dotnes's built-in `apu_init()` subroutine. `vrambuf.c` is covered by built-in `vrambuf_clear()`, `vrambuf_put()`, `vrambuf_end()`, `vrambuf_flush()`, and `set_vram_update()` subroutines. Neither is counted separately.

### Key Blockers (by frequency)

| Missing Feature | Samples Affected |
|-----------------|-----------------|
| User-defined functions with parameters | 25+ samples (byte params and return values now supported; ushort/string params pending) |
| Global/static arrays | 15+ samples |
| `typedef struct` / struct support | 8 samples (basic field access, `fixed`-buffer and `[InlineArray(N)]` fields supported; pointers to structs pending) |
| Direct APU/PPU register access | 5 samples (apu.c already covered by built-in `apu_init()`) |
| Mapper support (MMC3, UxROM) | 3 samples |
| CC65-specific libraries (conio, joystick) | 2 samples |

### Features Now Implemented

| Feature | Samples Unlocked |
|---------|-----------------|
| vrambuf module (`vrambuf_clear`, `vrambuf_put`, `vrambuf_end`, `vrambuf_flush`) | horizscroll, horizmask |
| `vrambuf_put(ushort, byte[], byte)` byte array overload (vertical VRAM writes) | horizmask |
| `split()` function | horizscroll, horizmask, statusbar |
| `pad_trigger()` / `pad_state()` | metatrigger, tint |
| Runtime `NTADR_A/B/C/D(x, y)` with runtime x or y | vrambuffer, horizmask |
| `set_vram_update(ushort)` overload | vrambuffer |
| `Beq_s` opcode (branch if equal) | vrambuffer |
| `Bge_s` opcode (branch if >=) | horizmask |
| `Brtrue`/`Brfalse` long-form branches (JMP trampoline) | horizmask |
| Runtime division by power-of-2 (LSR A) | horizmask |
| `updbuf` and `VRAMBUF_VERT` constants | horizmask |
| Vertical mirroring (`<NESMirroring>`) | statusbar, horizscroll, horizmask |
| Static local functions | statusbar (`scroll_demo`), horizscroll, horizmask |
| `ldarg` opcodes (function parameters) | horizscroll (infrastructure for user functions with byte params) |
| `ushort` argument passing to built-ins (`pushax`) | horizscroll (16-bit scroll values) |
| `incsp1`/`addysp` stack cleanup subroutines | horizscroll (parameter cleanup for user methods) |
| `for` loops | all samples (C# `for` compiles to `br_s`+`blt_s` IL pattern, fully supported) |
| `ushort` locals (16-bit zero page variables) | horizmask (smooth 16-bit scroll counter) |
| `enum` types (compile to plain integer IL, no transpiler changes needed) | climber, siegegame (enum values, switch on enum) |
| Struct support (`stfld`, `ldfld`, `ldloca.s`) — byte/ushort fields on zero page | aputest, climber, shoot2, siegegame (struct field access and arithmetic) |
| `switch/case` — sequential cases via IL `switch` opcode (CMP/BNE+JMP trampolines), non-sequential via beq.s chains | climber (`move_actor`, `draw_actor`), siegegame |
| User functions with return values (return value in A survives stack cleanup) | climber, siegegame, general user code |
| `bcd_add(ushort, ushort)` — software BCD addition, 16-bit return value handling | bcd, climber, shoot2 (score tracking) |
| Global/static variables (`stsfld`/`ldsfld`) — user-defined static fields at $0325+ | climber, shoot2, siegegame (game state) |
| `sbyte` (signed char) — negative constants, explicit narrowing and sign extension | climber, shoot2, siegegame |
| Arrays of structs — `newarr` struct, `ldelema`, `stfld`/`ldfld` with AbsoluteX | climber, shoot2, siegegame |
| `fixed`-buffer (`fixed byte buf[N]`) and `[InlineArray(N)]` fields in structs — buffer-indexed reads/writes via `ldflda` + `stind.i1`/`ldind.u1` | StructsTests (`FixedBufferConstantIndex`, `FixedBufferRuntimeIndex`, `InlineArrayConstantIndex`, `InlineArrayRuntimeIndex`) |
| `Array.Fill` / `Array.Copy` — inline 6502 fill/copy loops | climber, siegegame |
| ca65 assembler — full expression evaluator (&&, \|\|, !), conditional assembly, all addressing modes | fami (FamiTone2 linking) |
| Extern assembly linking — `static extern` → `JSR _func`, `.s` files assembled and linked | fami (FamiTone2, music data, SFX data) |
| `famitone_init` / `sfx_init` / `nmi_set_callback` / `music_play` / `sfx_play` | fami, climber (music and SFX) |

### Roadmap to climber.c

Prioritized TODO list of features needed to port climber.c, ordered by dependency and impact:

- [x] **User functions with return values** — byte return values work: the last computed value stays in A through `incsp` parameter cleanup and RTS. The caller's `HasReturnValue` check sets `_runtimeValueInA = true`. Verified with RoslynTests: constant return, parameterized return, return value stored to local.
- [x] **switch/case** — small switches use branch chains (beq.s, already supported). Larger sequential switches use the IL `switch` opcode (0x45) which emits CMP/BNE+JMP trampolines. `default:` clauses fall through correctly. Tested with SwitchSmall (3 cases), SwitchEnum (7 cases with enum), SwitchWithDefault (5-way byte with default), SwitchStateMachine (title/playing/over game-state pattern), and SwitchStateMachineWithRendering (full pal_col + vram_write rendering loop).
- [x] **BCD arithmetic** — `bcd_add(ushort, ushort)` built-in NESLib function backed by 6502 subroutine. Software BCD since NES CPU disabled hardware BCD mode. Also fixed: 16-bit return values from built-in functions now correctly store both bytes (STA+STX) to word locals.
- [x] **Global/static variables** — `stsfld`/`ldsfld` for user-defined static class fields. Allocated at `$0325+` (same region as locals). Both `static class State { public static byte x; }` and local variables work for the same patterns. Tested with store, load, and loop increment.
- [x] **sbyte (signed char)** — Two's-complement storage with explicit truncation/sign extension and promoted signed comparisons. See the [numeric model](numeric-model.md) for supported ranges and `int` limitations.
- [x] **Arrays of structs** — `newarr` for struct types allocates `count * structSize` bytes. `ldelema` computes element address (constant index: compile-time; variable index: multiply+TAX). Handles Roslyn's optimized `dup` pattern where array ref stays on the evaluation stack. `stfld`/`ldfld` work with both absolute and AbsoluteX addressing for array elements.
- [x] **memset/memcpy** — `System.Array.Fill<T>` → inline 6502 fill loop (`LDA #val; LDX #size-1; STA arr,X; DEX; BPL`). `System.Array.Copy` → inline copy loop (`LDX #0; LDA src,X; STA dst,X; INX; CPX #len; BNE`). BCL method names are type-qualified (e.g., `Array.Fill`) to avoid collisions with user functions. Handles Roslyn's eval-stack pattern (newarr+dup) where arrays are never stored to locals.
- [x] **FamiTone2 integration** — Full ca65-compatible assembler (`Ca65Assembler.cs`) supporting all 6502 instructions, conditional assembly, expression evaluation, label aliases. `famitone_init(string)`, `sfx_init(string)`, `nmi_set_callback(string)` NESLib stubs emit label address loads + JSR. Extern methods via `static extern` emit JSR with `_` prefix convention. FamiTone2 `.s` files assembled and linked into ROM. See `samples/fami/`.
- [x] **Bit shifts (Shr/Shl)** — Unsigned right shifts use LSR/ROR; signed right shifts preserve the sign. Left shifts use ASL/ROL. See the [numeric model](numeric-model.md) for signed-count limitations.
- [x] **Runtime-vs-runtime comparisons** — `EmitBranchCompare` detects LDA Absolute (runtime) vs LDA Immediate (constant) and emits `CMP $addr` or `CMP #imm` accordingly. Enables `for (i = 0; i < limit; i++)` where `limit` is a variable.
- [x] **Long-form branches** — All branch opcodes (Blt, Ble, Bge, Bgt, Bne_un, Beq) support both short (2-byte) and long (5-byte) IL forms. Long forms use inverted-condition + JMP trampolines to handle large code offsets.
