using dotnes;
using dotnes.ObjectModel;
using Xunit.Abstractions;

namespace dotnes.tests;

public class LocalsTests : ExecutionTests
{
    public LocalsTests(ITestOutputHelper output) : base(output) { }

    [Fact]
    public void EnumVariable()
    {
        // Enums compile to plain integer IL — no special transpiler support needed
        var bytes = GetProgramBytes(
            """
            pal_col(0, 0x30);
            GameState state = GameState.Playing;
            if (state == GameState.Playing)
                pal_col(1, 0x14);
            if (state == GameState.GameOver)
                pal_col(2, 0x27);
            ppu_on_all();
            while (true) ;

            enum GameState : byte { Title, Playing, GameOver }
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        // Verify key patterns: store enum value, compare, branch
        var hex = Convert.ToHexString(bytes);
        // GameState.Playing = 1, stored with LDA #$01 (A901)
        Assert.Contains("A901", hex);
        // CMP #$01 (C901) for == Playing
        Assert.Contains("C901", hex);
        // CMP #$02 (C902) for == GameOver
        Assert.Contains("C902", hex);
    }

    [Fact]
    public void StaticFieldStore()
    {
        // Static field via class — produces stsfld/ldsfld IL
        var bytes = GetProgramBytes(
            """
            State.brightness = 4;
            pal_bright(State.brightness);
            ppu_on_all();
            while (true) ;

            static class State { public static byte brightness; }
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        // STA absolute for store, LDA absolute for load
        Assert.Contains("8D", hex); // STA abs
        Assert.Contains("AD", hex); // LDA abs
    }

    [Fact]
    public void StaticFieldInLoop()
    {
        // Static field read and written in a loop — like climber.c globals
        var bytes = GetProgramBytes(
            """
            State.counter = 0;
            while (State.counter < 10) {
                pal_col(0, State.counter);
                State.counter = (byte)(State.counter + 1);
            }
            ppu_on_all();
            while (true) ;

            static class State { public static byte counter; }
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        // Should have STA absolute and LDA absolute for the static field
        Assert.Contains("8D", hex);
        Assert.Contains("AD", hex);
    }

    [Fact]
    public void LocalVarInFunction()
    {
        // Local variable passed to a user function — same as static field version
        var bytes = GetProgramBytes(
            """
            byte brightness = 4;
            apply_bright(brightness);
            ppu_on_all();
            while (true) ;

            static void apply_bright(byte b) { pal_bright(b); }
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        // Should have JSR calls: pusha, apply_bright, ppu_on_all
        int jsrCount = hex.Split("20").Length - 1;
        Assert.True(jsrCount >= 2, $"Expected at least 2 JSR calls, got {jsrCount}");
    }

    [Fact]
    public void LocalVarInLoop()
    {
        // Same logic as StaticFieldInLoop but using locals (already works)
        var bytes = GetProgramBytes(
            """
            byte counter = 0;
            while (counter < 10) {
                pal_col(0, counter);
                counter = (byte)(counter + 1);
            }
            ppu_on_all();
            while (true) ;
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        Assert.Contains("8D", hex); // STA absolute for local
        Assert.Contains("AD", hex); // LDA absolute for local reload
    }

    [Fact]
    public void SbyteNegativeConstant()
    {
        // sbyte -1 should emit LDA #$FF (two's complement)
        var bytes = GetProgramBytes(
            """
            sbyte vel = -1;
            pal_col(0, (byte)vel);
            ppu_on_all();
            while (true) ;
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        Assert.Contains("A9FF", hex); // LDA #$FF (-1 in two's complement)
    }

    [Fact]
    public void SbyteNegativeArithmetic()
    {
        // sbyte arithmetic: -5 + 3 = -2 (0xFE)
        var bytes = GetProgramBytes(
            """
            sbyte x = -5;
            x = (sbyte)(x + 3);
            pal_col(0, (byte)x);
            ppu_on_all();
            while (true) ;
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        Assert.Contains("A9FB", hex); // LDA #$FB (-5 in two's complement)
    }

    [Fact]
    public void IntPtrSize()
    {
        // IntPtr.Size should be 1 on the 6502 (8-bit CPU)
        var bytes = GetProgramBytes(
            """
            byte size = (byte)System.IntPtr.Size;
            pal_col(0, size);
            ppu_on_all();
            while (true) ;
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        Assert.Contains("A901", hex);  // LDA #$01 (IntPtr.Size = 1)
    }

    [Fact]
    public void SizeofNint()
    {
        // sizeof(nint) produces the same 6502 output as IntPtr.Size
        var bytes = GetProgramBytes(
            """
            unsafe
            {
                byte size = (byte)sizeof(nint);
                pal_col(0, size);
            }
            ppu_on_all();
            while (true) ;
            """,
            additionalAssemblyFiles: null,
            allowUnsafe: true);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        Assert.Contains("A901", hex);  // LDA #$01 (sizeof(nint) = 1)
    }

    [Fact]
    public void SizeofUshort()
    {
        // sizeof(ushort) is folded by Roslyn to ldc.i4.2 at compile time (no Sizeof opcode)
        var bytes = GetProgramBytes(
            """
            unsafe
            {
                byte size = (byte)sizeof(ushort);
                pal_col(0, size);
            }
            ppu_on_all();
            while (true) ;
            """,
            additionalAssemblyFiles: null,
            allowUnsafe: true);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        Assert.Contains("A902", hex);  // LDA #$02 (sizeof(ushort) = 2, folded by Roslyn)
    }

    [Fact]
    public void SizeofByte()
    {
        // sizeof(byte) is folded by Roslyn to ldc.i4.1 at compile time (no Sizeof opcode)
        var bytes = GetProgramBytes(
            """
            unsafe
            {
                byte size = (byte)sizeof(byte);
                pal_col(0, size);
            }
            ppu_on_all();
            while (true) ;
            """,
            additionalAssemblyFiles: null,
            allowUnsafe: true);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        Assert.Contains("A901", hex);  // LDA #$01 (sizeof(byte) = 1, folded by Roslyn)
    }

    [Fact]
    public void UshortReturnFromFunction()
    {
        // User function returning ushort
        var bytes = GetProgramBytes(
            """
            ushort val = get_addr(5);
            pal_col(0, (byte)val);
            ppu_on_all();
            while (true) ;

            static ushort get_addr(byte x) => (ushort)(x * 8 + 16);
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        Assert.Contains("A905", hex); // LDA #$05 (argument)
    }

    [Fact]
    public void UshortStoreAndLoad()
    {
        // Store ushort to local, load it back, use high/low bytes
        var bytes = GetProgramBytes(
            """
            byte x = rand8();
            ushort yy = (ushort)(x * 8 + 16);
            pal_col(0, (byte)yy);
            pal_col(1, (byte)(yy >> 8));
            while (true) ;
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);
    }

    // Expected = nametable base ($2000/$2400/$2800/$2C00) + row * 32 + column (2 * 32 + 1 = $41).
    [Theory]
    [InlineData("NTADR_A", 0x2041)]
    [InlineData("NTADR_B", 0x2441)]
    [InlineData("NTADR_C", 0x2841)]
    [InlineData("NTADR_D", 0x2C41)]
    public void FoldedNametableAddressStoredInWordLocal(string intrinsic, ushort expectedAddress)
    {
        // Bytes written to PPUADDR ($2006) by vram_adr: high byte first, then low byte.
        var writes = new List<byte>();
        ExecuteProgram($$"""
            // Constant args: the address is folded at compile time into A:X
            ushort address = {{intrinsic}}(1, 2);
            // Runtime condition keeps the local (and its store) from being optimized away
            if (peek(0x6000) != 0)
                address = 0x1234;
            vram_adr(address);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu => cpu.WriteBus = (address, value) =>
            {
                if (address == 0x2006)
                    writes.Add(value);
                // Still apply the write so the program behaves normally
                cpu.Memory[address] = value;
            });

        byte hi = (byte)(expectedAddress >> 8);
        byte lo = (byte)expectedAddress;
        Assert.Equal(new[] { hi, lo }, writes);
    }

    [Theory]
    [InlineData("NTADR_A", false, 0x20, false)]
    [InlineData("NTADR_B", false, 0x24, false)]
    [InlineData("NTADR_C", false, 0x28, false)]
    [InlineData("NTADR_D", false, 0x2C, false)]
    [InlineData("NTADR_A", true, 0x20, false)]
    [InlineData("NTADR_B", true, 0x24, false)]
    [InlineData("NTADR_C", true, 0x28, false)]
    [InlineData("NTADR_D", true, 0x2C, false)]
    [InlineData("NTADR_A", false, 0x20, true)]
    [InlineData("NTADR_D", true, 0x2C, true)]
    public void NametableAddressReturnedFromWordMethod(string intrinsic, bool runtime, byte expectedHigh, bool returnThroughLocal)
    {
        string call = $"{intrinsic}({(runtime ? "x" : "1")}, 2)";
        string returnAddress = returnThroughLocal
            ? $"ushort result = {call}; if (peek(0x6002) != 0) result = 0x2345; return result;"
            : $"return {call};";
        var writes = new List<byte>();
        ExecuteProgram($$"""
            vram_adr(GetAddress());
            ushort address = GetAddress();
            if (peek(0x6001) != 0)
                address = 0x1234;
            vram_adr(address);
            test_stop();
            while (true) ;

            static ushort GetAddress()
            {
                {{(runtime ? "byte x = peek(0x6000); x &= 31;" : "")}}
                {{returnAddress}}
            }

            static extern void test_stop();
            """, cpu =>
            {
                cpu.Memory[0x6000] = 1;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });

        Assert.Equal(new byte[] { expectedHigh, 0x41, expectedHigh, 0x41 }, writes);
    }

    [Theory]
    [InlineData("_ = NTADR_A(x, 2); return NTADR_B(2, 3);", 0x24, 0x62)]
    [InlineData("_ = NTADR_A(x, 2); ushort result = NTADR_B(2, 3); if (peek(0x6002) != 0) result = 0x2345; return result;", 0x24, 0x62)]
    [InlineData("_ = NTADR_B(2, 3); return NTADR_A(x, 2);", 0x20, 0x41)]
    public void MixedRuntimeAndFoldedNametableAddressReturnedFromWordMethod(string body, byte expectedHigh, byte expectedLow)
    {
        var writes = new List<byte>();
        ExecuteProgram($$"""
            vram_adr(GetAddress());
            ushort address = GetAddress();
            if (peek(0x6001) != 0)
                address = 0x1234;
            vram_adr(address);
            test_stop();
            while (true) ;

            static ushort GetAddress()
            {
                byte x = peek(0x6000);
                x &= 31;
                {{body}}
            }

            static extern void test_stop();
            """, cpu =>
            {
                cpu.Memory[0x6000] = 1;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });

        Assert.Equal(new byte[] { expectedHigh, expectedLow, expectedHigh, expectedLow }, writes);
    }

    // NTADR_A(1, 2) = $2041. vrambuf_put writes hi | $40 (horizontal), lo, length, data, $FF.
    [Theory]
    [InlineData("vram_adr(address = NTADR_A(1, 2));", 3, false)]
    [InlineData("vram_adr(other = address = NTADR_A(1, 2));", 3, false)]
    [InlineData("vrambuf_put(address = NTADR_A(1, 2), \"B\");", 2, true)]
    [InlineData("byte[] buf = new byte[1]; buf[0] = (byte)'B'; vrambuf_put(address = NTADR_A(1, 2), buf, 1);", 2, true)]
    public void FoldedNametableAddressPreservedThroughAssignmentExpression(string statement, int addressWrites, bool buffered)
    {
        var writes = new List<byte>();
        byte? shiftedByte = null;
        var cpu = ExecuteProgram($$"""
            ushort address, other = NTADR_A(1, 2);
            {{statement}}
            // Keep the locals live so Roslyn emits dup and stloc for the assignments.
            if (peek(0x6000) != 0)
            {
                address = 0x1234;
                other = 0x4321;
            }
            vram_adr(address);
            vram_adr(other);
            poke(0x6100, (byte)(peek(0x6001) >> 8));
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu => cpu.WriteBus = (address, value) =>
            {
                if (address == NESConstants.PPU_ADDR)
                    writes.Add(value);
                else if (address == 0x6100)
                    shiftedByte = value;
                cpu.Memory[address] = value;
            });

        Assert.Equal(Enumerable.Repeat(new byte[] { 0x20, 0x41 }, addressWrites).SelectMany(pair => pair), writes);
        if (buffered)
            Assert.Equal(new byte[] { 0x60, 0x41, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x105]);
        // A stale high byte from the duplicated address must not leak into a later shift.
        Assert.Equal((byte)0, shiftedByte);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData(0, 0x60, 0x41, "address")]
    [InlineData(1, 0x64, 0x62, "address")]
    [InlineData(0, 0x60, 0x41, "copy = address")]
    [InlineData(1, 0x64, 0x62, "copy = address")]
    public void StringVramBufferUsesRuntimeWordLocalAddress(byte branch, byte expectedHigh, byte expectedLow, string argument)
    {
        var cpu = ExecuteProgram($$"""
            ushort address = NTADR_A(1, 2);
            if (peek(0x6000) != 0)
                address = NTADR_B(2, 3);
            ushort copy = 0;
            vrambuf_put({{argument}}, "B");
            if (peek(0x6001) != 0)
                copy = 0;
            vram_adr(copy);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu => cpu.Memory[0x6000] = branch);

        Assert.Equal(new byte[] { expectedHigh, expectedLow, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x105]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData("static", 0, 0x60, 0x41)]
    [InlineData("static", 1, 0x64, 0x62)]
    [InlineData("captured", 0, 0x60, 0x41)]
    [InlineData("captured", 1, 0x64, 0x62)]
    [InlineData("cast", 0, 0x60, 0x41)]
    [InlineData("cast", 1, 0x64, 0x62)]
    public void StringVramBufferUsesRuntimeWordFieldsAndCasts(string kind, byte branch, byte expectedHigh, byte expectedLow)
    {
        var (setup, call, declaration) = kind switch
        {
            "static" => (
                "State.address = 0x2041; if (peek(0x6000) != 0) State.address = 0x2462;",
                "vrambuf_put(State.address, \"B\");",
                "static class State { public static ushort address; }"),
            "captured" => (
                "ushort address = 0x2041; if (peek(0x6000) != 0) address = 0x2462;",
                "Put();",
                "void Put() { vrambuf_put(address, \"B\"); }"),
            "cast" => (
                "short address; if (peek(0x6000) == 0) address = 0x2041; else address = 0x2462;",
                "vrambuf_put((ushort)address, \"B\");",
                ""),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var cpu = ExecuteProgram($$"""
            {{setup}}
            {{call}}
            test_stop();
            while (true) ;
            static extern void test_stop();
            {{declaration}}
            """, cpu => cpu.Memory[0x6000] = branch);

        Assert.Equal(new byte[] { expectedHigh, expectedLow, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x105]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData("vrambuf_put", "address", 0x60, 0x41)]
    [InlineData("vrambuf_put_vert", "address", 0xE0, 0x41)]
    [InlineData("vrambuf_put", "NTADR_B(1, row)", 0x64, 0x61)]
    [InlineData("vrambuf_put_vert", "NTADR_B(1, row)", 0xE4, 0x61)]
    public void ByteArrayVramBufferUsesRuntimeAssignedAddress(string put, string argument, byte high, byte low)
    {
        var writes = new List<byte>();
        var cpu = ExecuteProgram($$"""
            byte[] buf = new byte[1];
            buf[0] = (byte)'B';
            ushort address = NTADR_A(1, 2);
            if (peek(0x6000) != 0)
                address = NTADR_B(2, 3);
            byte row = peek(0x6001);
            ushort copy;
            {{put}}(copy = {{argument}}, buf, 1);
            if (peek(0x6002) != 0)
                copy = 0;
            vram_adr(copy);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu =>
            {
                cpu.Memory[0x6001] = 3;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });

        Assert.Equal(new byte[] { high, low, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x105]);
        Assert.Equal(new byte[] { (byte)(high & 0x3F), low }, writes);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData("vrambuf_put", 0, 0x60, 0x41)]
    [InlineData("vrambuf_put", 1, 0x64, 0x62)]
    [InlineData("vrambuf_put_vert", 0, 0xE0, 0x41)]
    [InlineData("vrambuf_put_vert", 1, 0xE4, 0x62)]
    public void ByteArrayVramBufferLoadsRuntimeStaticWordFieldAddress(string put, byte branch, byte high, byte low)
    {
        var cpu = ExecuteProgram($$"""
            byte[] buf = new byte[1];
            buf[0] = (byte)'B';
            State.address = 0x2041;
            if (peek(0x6000) != 0)
                State.address = 0x2462;
            {{put}}(State.address, buf, 1);
            test_stop();
            while (true) ;
            static extern void test_stop();
            static class State { public static ushort address; }
            """, cpu => cpu.Memory[0x6000] = branch);

        Assert.Equal(new byte[] { high, low, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x105]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData("vrambuf_put", 0, 0x60, 0x41)]
    [InlineData("vrambuf_put", 1, 0x64, 0x62)]
    [InlineData("vrambuf_put_vert", 0, 0xE0, 0x41)]
    [InlineData("vrambuf_put_vert", 1, 0xE4, 0x62)]
    public void ByteArrayVramBufferLoadsRuntimeCapturedWordFieldAddress(string put, byte branch, byte high, byte low)
    {
        var cpu = ExecuteProgram($$"""
            ushort address = 0x2041;
            if (peek(0x6000) != 0)
                address = 0x2462;
            Put();
            test_stop();
            while (true) ;
            static extern void test_stop();
            void Put()
            {
                byte[] buf = new byte[1];
                buf[0] = (byte)'B';
                {{put}}(address, buf, 1);
            }
            """, cpu => cpu.Memory[0x6000] = branch);

        Assert.Equal(new byte[] { high, low, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x105]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData("vrambuf_put", 0, 0x60, 0x41)]
    [InlineData("vrambuf_put", 1, 0x64, 0x62)]
    [InlineData("vrambuf_put_vert", 0, 0xE0, 0x41)]
    [InlineData("vrambuf_put_vert", 1, 0xE4, 0x62)]
    public void ByteArrayVramBufferLoadsRuntimeAddressThroughWordCast(string put, byte branch, byte high, byte low)
    {
        var cpu = ExecuteProgram($$"""
            byte[] buf = new byte[1];
            buf[0] = (byte)'B';
            short address;
            if (peek(0x6000) == 0)
                address = 0x2041;
            else
                address = 0x2462;
            {{put}}((ushort)address, buf, 1);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu => cpu.Memory[0x6000] = branch);

        Assert.Equal(new byte[] { high, low, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x105]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    // Exercise every nametable with both folded and runtime coordinates.
    [Theory]
    [InlineData("NTADR_A", false, 0x20)]
    [InlineData("NTADR_B", false, 0x24)]
    [InlineData("NTADR_C", false, 0x28)]
    [InlineData("NTADR_D", false, 0x2C)]
    [InlineData("NTADR_A", true, 0x20)]
    [InlineData("NTADR_B", true, 0x24)]
    [InlineData("NTADR_C", true, 0x28)]
    [InlineData("NTADR_D", true, 0x2C)]
    public void NametableAddressStoredInWordStaticField(string intrinsic, bool runtime, byte expectedHigh)
    {
        // Keep runtime x in a real local; the emulator supplies the same x = 1 as the folded case.
        string call = $"{intrinsic}({(runtime ? "x" : "1")}, 2)";
        var writes = new List<byte>();
        ExecuteProgram($$"""
            {{(runtime ? "byte x = peek(0x6000); x &= 31;" : "")}}
            // Read a standalone store back from the field.
            State.address = {{call}};
            vram_adr(State.address);
            // Check both the assignment expression and the stored field.
            vram_adr(State.assigned = {{call}});
            vram_adr(State.assigned);
            // Check the expression and every destination in a chain of stores.
            vram_adr(State.first = State.second = State.third = {{call}});
            vram_adr(State.first);
            vram_adr(State.second);
            vram_adr(State.third);
            test_stop();
            while (true) ;

            static extern void test_stop();
            static class State { public static ushort address, assigned, first, second, third; }
            """, cpu =>
            {
                cpu.Memory[0x6000] = 1;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });

        // Each vram_adr writes the high byte first, then the low byte ($41).
        Assert.Equal(new byte[]
        {
            expectedHigh, 0x41, expectedHigh, 0x41, expectedHigh, 0x41,
            expectedHigh, 0x41, expectedHigh, 0x41, expectedHigh, 0x41, expectedHigh, 0x41,
        }, writes);
    }

    [Fact]
    public void RuntimeNametableStaticFieldStoreDoesNotAffectNextFoldedStore()
    {
        var writes = new List<byte>();
        ExecuteProgram("""
            byte x = peek(0x6000);
            x &= 31;
            // A runtime result must not leave stale scratch state for the folded store.
            State.runtime = NTADR_C(x, 2);
            State.folded = NTADR_B(3, 4);
            vram_adr(State.runtime);
            vram_adr(State.folded);
            test_stop();
            while (true) ;

            static extern void test_stop();
            static class State { public static ushort runtime, folded; }
            """, cpu =>
            {
                cpu.Memory[0x6000] = 1;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });

        // NTADR_C(1, 2) = $2841; NTADR_B(3, 4) = $2483.
        Assert.Equal(new byte[] { 0x28, 0x41, 0x24, 0x83 }, writes);
    }

    [Fact]
    public void WordStaticFieldAssignmentPreservesHighByteStore()
    {
        var ppuWrites = new List<byte>();
        var cpu = ExecuteProgram("""
            byte[] buf = new byte[1];
            buf[0] = (byte)'B';
            vrambuf_put(State.address = 0x2041, buf, 1);
            vram_adr(State.address);
            test_stop();
            while (true) ;
            static extern void test_stop();
            static class State { public static ushort address; }
            """, cpu => cpu.WriteBus = (address, value) =>
            {
                if (address == NESConstants.PPU_ADDR)
                    ppuWrites.Add(value);
                cpu.Memory[address] = value;
            });

        Assert.Equal(new byte[] { 0x20, 0x41 }, ppuWrites);
        Assert.Equal(new byte[] { 0x60, 0x41, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x105]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData("vrambuf_put", 0, 0x60, 0x41)]
    [InlineData("vrambuf_put", 1, 0x64, 0x62)]
    [InlineData("vrambuf_put_vert", 0, 0xE0, 0x41)]
    [InlineData("vrambuf_put_vert", 1, 0xE4, 0x62)]
    public void VramBufferUsesRuntimeValueFromWordFieldAssignment(string put, byte branch, byte expectedHigh, byte expectedLow)
    {
        var ppuWrites = new List<byte>();
        var cpu = ExecuteProgram($$"""
            byte[] buf = new byte[1];
            buf[0] = (byte)'B';
            State.source = 0x2041;
            if (peek(0x6000) != 0)
                State.source = 0x2462;
            {{put}}(State.dest = State.source, buf, 1);
            vram_adr(State.dest);
            test_stop();
            while (true) ;
            static extern void test_stop();
            static class State { public static ushort source; public static ushort dest; }
            """, cpu =>
            {
                cpu.Memory[0x6000] = branch;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        ppuWrites.Add(value);
                    cpu.Memory[address] = value;
                };
            });

        Assert.Equal(new byte[] { expectedHigh, expectedLow, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x105]);
        Assert.Equal(new byte[] { (byte)(expectedHigh & 0x3F), expectedLow }, ppuWrites);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData("vrambuf_put", "buf, 1", 0x64)]
    [InlineData("vrambuf_put_vert", "buf, 1", 0xE4)]
    [InlineData("vrambuf_put", "\"B\"", 0x64)]
    public void VramBufferUsesRuntimeNametableAddressAssignedToStaticField(string put, string data, byte expectedHigh)
    {
        var writes = new List<byte>();
        var cpu = ExecuteProgram($$"""
            {{(data == "buf, 1" ? "byte[] buf = new byte[1]; buf[0] = (byte)'B';" : "")}}
            byte x = peek(0x6000);
            x &= 31;
            {{put}}(State.address = NTADR_B(x, 2), {{data}});
            vram_adr(State.address);
            test_stop();
            while (true) ;

            static extern void test_stop();
            static class State { public static ushort address; }
            """, cpu =>
            {
                cpu.Memory[0x6000] = 3;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });

        // The buffer gets the direction flag; the stored word remains $2443.
        Assert.Equal(new byte[] { expectedHigh, 0x43, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x105]);
        Assert.Equal(new byte[] { 0x24, 0x43 }, writes);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void ByteMaxValue()
    {
        // Regression test: byte value 255 must use 1-byte store path.
        // Without the <= byte.MaxValue fix, 255 falls to the ushort branch
        // which calls RemoveLastInstructions(2) when only 1 instruction was
        // emitted by WriteLdc(byte), corrupting the preceding JSR.
        var bytes = GetProgramBytes("""
            pal_col(0, 0x30);
            byte x = 255;
            pal_col(1, x);
            while (true) ;
            """);

        var hex = Convert.ToHexString(bytes);

        // Verify correct 1-byte store: LDA #$FF (A9FF), STA $0325 (8D2503)
        Assert.Contains("A9FF", hex);
        Assert.Contains("8D2503", hex);

        // Verify no 2-byte ushort high-byte store: STX $0326 (8E2603)
        // If the ushort branch ran, it would emit STX for the high byte
        Assert.DoesNotContain("8E2603", hex);
    }

    [Fact]
    public void WordStaticField_StoreImmediate()
    {
        // ushort static field should get 2 bytes and store both lo/hi
        var bytes = GetProgramBytes(
            """
            G.word_val = 300;
            while (true) ;

            static class G { public static ushort word_val; }
            """);
        var hex = Convert.ToHexString(bytes);
        // 300 = 0x012C: LDA #$2C (A92C), STA abs (8D), LDX #$01 or STX abs (8E)
        Assert.Contains("A92C", hex); // LDA #$2C (low byte)
        Assert.Contains("8E", hex);   // STX abs (high byte store)
    }

    [Fact]
    public void WordStaticField_LoadZeroExtend()
    {
        // Storing a byte field value into a word field should zero-extend the high byte
        var bytes = GetProgramBytes(
            """
            G.byte_val = 42;
            G.int_val = G.byte_val;
            while (true) ;

            static class G
            {
                public static byte byte_val;
                public static short int_val;
            }
            """);
        var hex = Convert.ToHexString(bytes);
        // Zero-extend: LDA #$00 (A900) for high byte
        Assert.Contains("A900", hex);
    }

    [Fact]
    public void WordStaticField_LoadWord()
    {
        // Loading a ushort field should emit LDA abs + LDX abs (16-bit)
        var bytes = GetProgramBytes(
            """
            G.word_val = 300;
            byte lo = (byte)G.word_val;
            pal_col(0, lo);
            while (true) ;

            static class G { public static ushort word_val; }
            """);
        var hex = Convert.ToHexString(bytes);
        // LDX absolute = AE (loading high byte of word field)
        Assert.Contains("AE", hex);
    }

    [Fact]
    public void WordStaticField_TwoByteAllocation()
    {
        // Word fields should not overlap adjacent fields.
        // byte_val at $0325 (1 byte), int_val at $0326 (2 bytes), word_val at $0328 (2 bytes)
        var bytes = GetProgramBytes(
            """
            G.byte_val = 1;
            G.int_val = 2;
            G.word_val = 3;
            while (true) ;

            static class G
            {
                public static byte byte_val;
                public static short int_val;
                public static ushort word_val;
            }
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        _logger.WriteLine($"WordStaticField_TwoByteAllocation hex: {hex}");

        // Fields are allocated alphabetically: byte_val@$0325, int_val@$0326-7, word_val@$0328-9
        // Store byte_val=1: LDA #1 (A901), STA $0325 (8D2503)
        Assert.Contains("8D2503", hex);
        // Store int_val=2 low: STA $0326 (8D2603)
        Assert.Contains("8D2603", hex);
        // Store int_val=2 high: STA $0327 (8D2703) — zero or value high byte
        Assert.Contains("8D2703", hex);
        // Store word_val=3 low: STA $0328 (8D2803)
        Assert.Contains("8D2803", hex);
        // Store word_val=3 high: STA $0329 (8D2903)
        Assert.Contains("8D2903", hex);
    }

    // ===================================================================
    // Converted from pre-compiled test DLLs → inline Roslyn tests
    // ===================================================================

    [Fact]
    public void StaticFieldOverflow_Throws()
    {
        // Allocating too many static fields must throw, not silently corrupt memory.
        // MaxLocalBytes is 0x0800 - 0x0325 = 1243 bytes.
        // 13 byte[100] arrays = 1300 bytes, which exceeds the limit.
        var fieldDecls = new System.Text.StringBuilder();
        var fieldUsage = new System.Text.StringBuilder();
        for (int i = 0; i < 13; i++)
        {
            fieldDecls.AppendLine($"    public static byte[] f{i:D2};");
            fieldUsage.AppendLine($"G.f{i:D2} = new byte[100];");
        }

        var source = fieldUsage.ToString() + """

            ppu_on_all();
            while (true) ;

            static class G
            {
            """ + fieldDecls.ToString() + "}";

        var ex = Assert.Throws<TranspileException>(() =>
            GetProgramBytes(source));
        Assert.Contains("1300 bytes", ex.Message);
        Assert.Contains("NES RAM", ex.Message);
        Assert.Contains("$0325", ex.Message);
    }

    [Fact]
    public void IncrementLocalIndex4_UsesStlocS()
    {
        // Regression test for #485: GetStlocIndex must handle Stloc_s (local index > 3).
        // With 5+ locals, the compiler uses Stloc_s for the 5th local (index 4).
        // Before the fix, GetStlocIndex returned null for Stloc_s, so the x++ pattern
        // was not detected and the less efficient pushax/popax path was used instead of INC.
        var bytes = GetProgramBytes(
            """
            byte a = 1;
            byte b = 2;
            byte c = 3;
            byte d = 4;
            byte e = 5;
            pal_col(0, a);
            pal_col(1, b);
            pal_col(2, c);
            pal_col(3, d);
            ppu_on_all();
            while (true)
            {
                ppu_wait_nmi();
                e++;
                pal_col(0, e);
            }
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        _logger.WriteLine($"IncrementLocalIndex4 hex: {hex}");

        // Local e (index 4) is at address $0329. INC absolute = EE.
        // The optimized x++ pattern should emit EE2903 (INC $0329).
        Assert.Contains("EE2903", hex);
    }

    [Fact]
    public void TwoLocals_AddModulo_AssignBack()
    {
        var cpu = ExecuteProgram("""
            byte y1 = 2;
            byte x1 = 5;
            byte nx;
            nx = (byte)((x1 + y1) % 32);
            x1 = nx;
            vrambuf_put(NTADR_A(x1, y1), "B");
            test_stop(); while (true);
            static extern void test_stop();
            """);
        Assert.Equal(new byte[] { 0x60, 0x47, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x105]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void TwoLocals_UshortIntermediates_DualAssignBack()
    {
        // Regression test from issue #516:
        // ushort intermediates nx/ny, both byte locals reassigned in sequence.
        // Roslyn optimizes away `stloc ny` and keeps ny on the IL evaluation
        // stack across the next `stloc x1`. The transpiler must preserve ny
        // for the subsequent `stloc y1`, otherwise y1 gets the
        // value of nx (producing position (2,2) instead of (2,3)).
        var cpu = ExecuteProgram("""
            byte y1 = 1;
            byte x1 = 1;
            ushort nx;
            ushort ny;
            nx = (byte)((x1 + y1) % 32);
            ny = (byte)((x1 + y1 * 2) % 16);
            x1 = (byte)nx;
            y1 = (byte)ny;
            vrambuf_put(NTADR_A(x1, y1), "B");
            poke(0x6000, x1);
            poke(0x6001, y1);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """);
        Assert.Equal(new byte[] { 2, 3 }, cpu.Memory[0x6000..0x6002]);
    }

    [Fact]
    public void TwoByteLocals_RuntimeIntermediates_DualAssignBack()
    {
        // Same pattern but using byte intermediates instead of ushort. The
        // fix should generalize: when Roslyn keeps a runtime value on the
        // IL stack across an intervening stloc, the next stloc must recover it.
        var cpu = ExecuteProgram("""
            byte y1 = 1;
            byte x1 = 1;
            byte nx;
            byte ny;
            nx = (byte)((x1 + y1) % 32);
            ny = (byte)((x1 + y1 * 2) % 16);
            x1 = nx;
            y1 = ny;
            vrambuf_put(NTADR_A(x1, y1), "B");
            poke(0x6000, x1);
            poke(0x6001, y1);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """);
        Assert.Equal(new byte[] { 2, 3 }, cpu.Memory[0x6000..0x6002]);
    }

    [Fact]
    public void TwoLocals_UshortIntermediates_NoNTADR()
    {
        // Same pattern without NTADR_A — verify the fix is independent of
        // the call site. After the dual assignment, x1+y1 should be 5
        // (nx=2, ny=3 → x1=2, y1=3 → 2+3=5), so pal_col(2, 5) is emitted.
        var cpu = ExecuteProgram("""
            byte y1 = 1;
            byte x1 = 1;
            ushort nx;
            ushort ny;
            nx = (byte)((x1 + y1) % 32);
            ny = (byte)((x1 + y1 * 2) % 16);
            x1 = (byte)nx;
            y1 = (byte)ny;
            pal_col(x1, y1);
            poke(0x6000, x1);
            poke(0x6001, y1);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """);
        Assert.Equal(new byte[] { 2, 3 }, cpu.Memory[0x6000..0x6002]);
    }
}
