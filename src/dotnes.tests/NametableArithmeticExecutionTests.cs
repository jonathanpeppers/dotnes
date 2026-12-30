using System.Text.RegularExpressions;
using Xunit.Abstractions;

namespace dotnes.tests;

public class NametableArithmeticExecutionTests(ITestOutputHelper output) : ExecutionTests(output)
{
    // x = 3, y = 5, z = 2
    [Theory]
    [InlineData("x, y", 3, 5)]
    [InlineData("y, x", 5, 3)]
    [InlineData("x, (byte)(y + 1)", 3, 6)]
    [InlineData("(byte)(x + 1), y", 4, 5)]
    [InlineData("(byte)(1 + x), y", 4, 5)]
    [InlineData("(byte)(x + z), (byte)(y + z)", 5, 7)]
    [InlineData("x, (byte)(y - z)", 3, 3)]
    [InlineData("x, (byte)(29 - y)", 3, 24)]
    [InlineData("x, (byte)(y * 2)", 3, 10)]
    [InlineData("x, (byte)(y + z + 1)", 3, 8)]
    [InlineData("x, (byte)(3 | (y + z))", 3, 7)]
    [InlineData("x, (byte)(8 | (y + z))", 3, 15)]
    [InlineData("x, (byte)(8 + (y + z))", 3, 15)]
    [InlineData("x, (byte)(8 - (y + 1))", 3, 2)]
    [InlineData("x, (byte)(8 + (y + 1))", 3, 14)]
    [InlineData("x, (byte)(29 - (y + z))", 3, 22)]
    [InlineData("x, (byte)(15 ^ (y + z))", 3, 8)]
    [InlineData("x, (byte)(15 & (y + z))", 3, 7)]
    [InlineData("x, (byte)(4 + z * 6)", 3, 16)]
    [InlineData("x, peek(0x6001)", 3, 5)]
    [InlineData("peek(0x6000), (byte)(y + 1)", 3, 6)]
    [InlineData("(byte)(x == 0 ? z : x), (byte)(y + z)", 3, 7)]
    [InlineData("3, y", 3, 5)]
    [InlineData("3, (byte)(y + z)", 3, 7)]
    [InlineData("3, (byte)(8 | (y + z))", 3, 15)]
    [InlineData("3, (byte)(8 - (y + 1))", 3, 2)]
    public void RuntimeArgumentsKeepColumnRowAndStack(string arguments, int column, int row)
    {
        string body = $"vram_adr(NTADR_A({arguments})); vram_put(x); vram_put(y); vram_put(z);";
        string load = "x = peek(0x6000); y = peek(0x6001); z = peek(0x6002);";
        var (cpu, addresses, data) = RunAndRecordPpu($$"""
            byte x, y, z;
            {{load}}
            {{body}}
            Parameters(3, 5, 2);
            Locals(9);
            {{Regex.Replace(load + body, @"\b[xyz]\b", "State.$0")}}
            test_stop();
            while (true) ;

            static void Parameters(byte x, byte y, byte z) { {{body}} }
            static void Locals(byte unused) { byte x, y, z; {{load}} {{body}} }
            static extern void test_stop();
            static class State { public static byte x, y, z; }
            """);

        Assert.Equal(Enumerable.Repeat(NESLib.NTADR_A((byte)column, (byte)row), 4), addresses);
        Assert.Equal(Enumerable.Repeat(new byte[] { 3, 5, 2 }, 4).SelectMany(values => values), data);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Fact]
    public void ConditionalColumnKeepsComputedRowOnBothArms()
    {
        var (cpu, addresses, _) = RunAndRecordPpu("""
            Draw(0, 5, 2);
            Draw(3, 5, 2);
            test_stop();
            while (true) ;

            static void Draw(byte x, byte y, byte z)
            {
                vram_adr(NTADR_A(x == 0 ? z : x, (byte)(y + z)));
            }
            static extern void test_stop();
            """);

        Assert.Equal(new ushort[] { 0x20E2, 0x20E3 }, addresses);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Fact]
    public void ComputedRowReachesScreenEdgeAndWrapsAtByteBoundary()
    {
        var (cpu, addresses, _) = RunAndRecordPpu("""
            Draw(31, 28, 1);
            Draw(31, 255, 1);
            test_stop();
            while (true) ;

            static void Draw(byte column, byte row, byte offset)
            {
                vram_adr(NTADR_B(column, (byte)(row + offset)));
            }
            static extern void test_stop();
            """);

        Assert.Equal(new ushort[] { 0x27BF, 0x241F }, addresses);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Fact]
    public void RuntimeColumnsSurviveLoopsBranchesAndLaterParameterReads()
    {
        var (cpu, addresses, data) = RunAndRecordPpu("""
            byte[] columns = [9, 7];
            Draw(3, columns, 5);
            test_stop();
            while (true) ;

            static void Draw(byte x, byte[] columns, byte y)
            {
                for (byte i = 0; i < 2; i++)
                    vram_adr(NTADR_A(x, (byte)(y + i)));
                if (y != 0)
                    vram_adr(NTADR_A(columns[1], y));
                ushort address = NTADR_A(x, (byte)(y + 1));
                vram_adr(address);
                vram_adr((ushort)(NTADR_A(x, y) + 1));
                vram_adr(NTADR_A(x++, (byte)(y + 1)));
                vram_put(x);
                vram_put(columns[0]);
                vram_put(y);
            }
            static extern void test_stop();
            """);

        Assert.Equal(new[]
        {
            NESLib.NTADR_A(3, 5), NESLib.NTADR_A(3, 6), NESLib.NTADR_A(7, 5),
            NESLib.NTADR_A(3, 6), NESLib.NTADR_A(4, 5), NESLib.NTADR_A(3, 6)
        }, addresses);
        Assert.Equal(new byte[] { 4, 9, 5 }, data);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Theory]
    [InlineData("NTADR_A", 0x2041)]
    [InlineData("NTADR_B", 0x2441)]
    [InlineData("NTADR_C", 0x2841)]
    [InlineData("NTADR_D", 0x2C41)]
    public void RuntimeColumnsKeepConstantRow(string intrinsic, int expected)
    {
        var (cpu, addresses, data) = RunAndRecordPpu($$"""
            State.column = peek(0x6003);
            vram_adr({{intrinsic}}(State.column, 2));
            vram_put(State.column);
            byte local = peek(0x6003);
            vram_adr({{intrinsic}}(local, 2));
            vram_adr({{intrinsic}}(peek(0x6003), 2));
            Parameter(1);
            Copy(1);
            Local(7);
            test_stop();
            while (true) ;

            static void Parameter(byte x) { vram_adr({{intrinsic}}(x, 2)); }
            static void Copy(byte x) { byte column = x; vram_adr({{intrinsic}}(column, 2)); }
            static void Local(byte unused) { byte x = peek(0x6003); x &= 31; vram_adr({{intrinsic}}(x, 2)); }
            static extern void test_stop();
            static class State { public static byte column; }
            """);

        Assert.Equal(Enumerable.Repeat((ushort)expected, 6), addresses);
        Assert.Equal(new byte[] { 1 }, data);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData("vrambuf_put(NTADR_A(x, 2), \"B\");", 0x6041)]
    [InlineData("vrambuf_put(NTADR_A(x, (byte)(y + 1)), \"B\");", 0x6081)]
    [InlineData("byte[] text = new byte[1]; text[0] = (byte)'B'; vrambuf_put(NTADR_A(x, 2), text, 1);", 0x6041)]
    [InlineData("byte[] text = new byte[1]; text[0] = (byte)'B'; vrambuf_put(NTADR_A(x, y), text, 1);", 0x6061)]
    [InlineData("byte[] text = new byte[1]; text[0] = (byte)'B'; vrambuf_put_vert(NTADR_A(x, 2), text, 1);", 0xE041)]
    [InlineData("byte[] text = new byte[1]; text[0] = (byte)'B'; vrambuf_put_vert(NTADR_A(x, (byte)(y + 1)), text, 1);", 0xE081)]
    public void ParameterColumnCanFillVramBuffers(string body, int expected)
    {
        var (cpu, _, _) = RunAndRecordPpu($$"""
            Draw(1, 3);
            test_stop();
            while (true) ;

            static void Draw(byte x, byte y) { {{body}} }
            static extern void test_stop();
            """);

        Assert.Equal(new byte[] { (byte)(expected >> 8), (byte)expected, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x105]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void NametableAddressAsNestedCallArgumentKeepsCallerStackBalanced()
    {
        var cpu = ExecuteProgram("""
            Draw(3, 5, 2);
            test_stop();
            while (true) ;

            static void Draw(byte a, byte b, byte c)
            {
                Sink(a, (byte)NTADR_A(b, 2), c);
                Sink2(a, (byte)NTADR_A(b, c), b);
                Sink3(a, (byte)NTADR_A(3, (byte)(b + 1)), c);
                Sink4(a, (byte)NTADR_A(b, (byte)(8 | (b + c))), c);
                SinkPair(a, (byte)NTADR_A(b, 2));
                SinkPair2(3, (byte)NTADR_A(b, 2));
            }
            static void Sink(byte first, byte second, byte third)
            {
                poke(0x6010, first);
                poke(0x6011, second);
                poke(0x6012, third);
            }
            static void Sink2(byte first, byte second, byte third)
            {
                poke(0x6013, first);
                poke(0x6014, second);
                poke(0x6015, third);
            }
            static void Sink3(byte first, byte second, byte third)
            {
                poke(0x6016, first);
                poke(0x6017, second);
                poke(0x6018, third);
            }
            static void Sink4(byte first, byte second, byte third)
            {
                poke(0x6019, first);
                poke(0x601A, second);
                poke(0x601B, third);
            }
            static void SinkPair(byte first, byte second)
            {
                poke(0x601C, first);
                poke(0x601D, second);
            }
            static void SinkPair2(byte first, byte second)
            {
                poke(0x601E, first);
                poke(0x601F, second);
            }
            static extern void test_stop();
            """);

        Assert.Equal(new byte[]
        {
            3, (byte)NESLib.NTADR_A(5, 2), 2,
            3, (byte)NESLib.NTADR_A(5, 2), 5,
            3, (byte)NESLib.NTADR_A(3, 6), 2,
            3, (byte)NESLib.NTADR_A(5, 15), 2,
            3, (byte)NESLib.NTADR_A(5, 2),
            3, (byte)NESLib.NTADR_A(5, 2),
        }, cpu.Memory[0x6010..0x6020]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Fact]
    public void DynamicPokeAddressSurvivesComputedNametableValue()
    {
        var cpu = ExecuteProgram("""
            byte x = peek(0x6000), y = peek(0x6001), z = peek(0x6002), i = peek(0x6003);
            poke((ushort)(0x6100 + i), (byte)NTADR_A(x, (byte)(y + z)));
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu =>
        {
            new byte[] { 3, 5, 2, 1 }.CopyTo(cpu.Memory, 0x6000);
            new byte[] { 0x55, 0, 0x66 }.CopyTo(cpu.Memory, 0x6100);
        });

        Assert.Equal(new byte[] { 0x55, 0xE3, 0x66 }, cpu.Memory[0x6100..0x6103]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Theory]
    [InlineData("one_vram_buffer((byte)'B', NTADR_A(x, 2));", 0x2041, (byte)'B')]
    [InlineData("one_vram_buffer((byte)'B', NTADR_A(x, (byte)(z + 1)));", 0x2061, (byte)'B')]
    [InlineData("one_vram_buffer(y, NTADR_A(x, z));", 0x2041, 5)]
    [InlineData("one_vram_buffer(y, NTADR_A(x, (byte)(z + 1)));", 0x2061, 5)]
    [InlineData("one_vram_buffer(y, NTADR_A(1, 2));", 0x2041, 5)]
    [InlineData("one_vram_buffer(y, NTADR_A(x, y = z));", 0x2041, 5)]
    [InlineData("one_vram_buffer(y, 0x2041);", 0x2041, 5)]
    [InlineData("one_vram_buffer((byte)(y + 1), NTADR_A(x, z));", 0x2041, 6)]
    [InlineData("one_vram_buffer((byte)(y + 1), 0x2041);", 0x2041, 6)]
    public void OuterCallPushaBeforeNametableAddressIsNotConsumed(string body, int expected, byte data)
    {
        var cpu = ExecuteProgram($$"""
            clear_vram_buffer();
            Draw(1, 5, 2);
            test_stop();
            while (true) ;

            static void Draw(byte x, byte y, byte z) { {{body}} }
            static extern void test_stop();
            """);

        // one_vram_buffer writes [hi, lo, data, 0xFF] to VRAM_BUF ($0100)
        Assert.Equal(new byte[] { (byte)(expected >> 8), (byte)expected, data, 0xFF }, cpu.Memory[0x100..0x104]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Theory]
    [InlineData("vram_fill(y, NTADR_A(x, z));", 0x2041, 5)]
    [InlineData("vram_fill(y, (ushort)(NTADR_A(x, z) & 7));", 1, 5)]
    [InlineData("vram_fill(y, (ushort)(NTADR_A(x, (byte)(z + 1)) & 7));", 1, 5)]
    [InlineData("vram_fill(y, (ushort)(NTADR_A(x, y = z) & 7));", 1, 5)]
    [InlineData("vram_fill(y, z);", 2, 5)]
    [InlineData("vram_fill(y, 4);", 4, 5)]
    [InlineData("vram_fill(y, 0x0104);", 0x0104, 5)]
    [InlineData("vram_fill((byte)(y + 1), 0x0104);", 0x0104, 6)]
    [InlineData("byte tile = y; vram_fill(tile, 3);", 3, 5)]
    public void VramFillPreservesRuntimeTileAndStack(string body, int expectedCount, byte expectedTile)
    {
        var (cpu, _, data) = RunAndRecordPpu($$"""
            Draw(1, 5, 2);
            test_stop();
            while (true) ;

            static void Draw(byte x, byte y, byte z)
            {
                {{body}}
                poke(0x6100, x);
                poke(0x6101, z);
            }
            static extern void test_stop();
            """);

        Assert.Equal(Enumerable.Repeat(expectedTile, expectedCount), data);
        Assert.Equal(new byte[] { 1, 2 }, cpu.Memory[0x6100..0x6102]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Fact]
    public void DefaultNesLibMultiArgCallsPreserveArgumentsAndParamOffsets()
    {
        var cpu = ExecuteProgram("""
            clear_vram_buffer();
            Exercise(1, 64, 32);
            test_stop();
            while (true) ;

            static void Exercise(byte a, byte b, byte c)
            {
                byte[] idx = new byte[2];
                idx[0] = 3;
                pal_col(a, b);
                poke(0x6100, c);
                pal_col(0, c);
                pal_col(idx[0], c);
                pal_col(2, (byte)NTADR_A(a, 2));
                poke(0x6101, a);
                ushort ppu = get_ppu_addr(0, 24, 16);
                poke(0x6102, (byte)ppu);
                poke(0x6103, (byte)(ppu >> 8));
                poke(0x6104, b);
                ushort at = get_at_addr(a, b, c);
                poke(0x6105, (byte)at);
                poke(0x6106, (byte)(at >> 8));
                poke(0x6107, a);
                one_vram_buffer(b, get_ppu_addr(0, 24, c));
                poke(0x6108, a);
                poke(0x6109, c);
            }
            static extern void test_stop();
            """);

        Assert.Equal(32, cpu.Memory[NESConstants.PAL_BUF + 0]);
        Assert.Equal(64, cpu.Memory[NESConstants.PAL_BUF + 1]);
        Assert.Equal(0x41, cpu.Memory[NESConstants.PAL_BUF + 2]);
        Assert.Equal(32, cpu.Memory[NESConstants.PAL_BUF + 3]);
        // get_ppu_addr(0, 24, 16) = $2043, get_at_addr(1, 64, 32) = $27CA
        Assert.Equal(new byte[] { 32, 1, 0x43, 0x20, 64, 0xCA, 0x27, 1, 1, 32 }, cpu.Memory[0x6100..0x610A]);
        // one_vram_buffer(64, get_ppu_addr(0, 24, 32) = $2083) -> [0x20, 0x83, 64, 0xFF]
        Assert.Equal(new byte[] { 0x20, 0x83, 64, 0xFF }, cpu.Memory[0x100..0x104]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Theory]
    [InlineData("multi_vram_buffer_horz(text, 1, NTADR_A(x, 2));", 0x6041)]
    [InlineData("multi_vram_buffer_horz(text, 1, NTADR_A(x, (byte)(y + 1)));", 0x6081)]
    [InlineData("multi_vram_buffer_horz(text, 1, NTADR_A(1, (byte)(y + 1)));", 0x6081)]
    public void MultiVramBufferPushaBeforeNametableAddressIsNotConsumed(string body, int expected)
    {
        var cpu = ExecuteProgram($$"""
            clear_vram_buffer();
            byte[] text = new byte[1];
            text[0] = (byte)'B';
            Draw(text, 1, 3);
            test_stop();
            while (true) ;

            static void Draw(byte[] text, byte x, byte y) { {{body}} }
            static extern void test_stop();
            """);

        Assert.Equal(new byte[] { (byte)(expected >> 8), (byte)expected, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x105]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Fact]
    public void NarrowingAndDuplicatingNametableAddressKeepsLowByte()
    {
        var cpu = ExecuteProgram("""
            byte x = peek(0x6000);
            byte y = peek(0x6001);
            byte a = (byte)((sbyte)NTADR_A(y, 2) + 1);
            byte b = (byte)((sbyte)NTADR_A(5, 2) + 1);
            ushort w;
            byte q = (byte)(w = NTADR_A(x, y));
            ushort w2;
            byte sq = (byte)(sbyte)(w2 = NTADR_A(x, y));
            ushort w3;
            byte q3 = (byte)((sbyte)(w3 = NTADR_A(3, 5)) + 1);
            short ext = (short)(sbyte)NTADR_A(x, y);
            poke(0x6010, a);
            poke(0x6011, b);
            poke(0x6012, (byte)w);
            poke(0x6013, (byte)(w >> 8));
            poke(0x6014, q);
            poke(0x6015, (byte)w2);
            poke(0x6016, (byte)(w2 >> 8));
            poke(0x6017, sq);
            poke(0x6018, (byte)ext);
            poke(0x6019, (byte)(ext >> 8));
            poke(0x601A, (byte)w3);
            poke(0x601B, (byte)(w3 >> 8));
            poke(0x601C, q3);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu => new byte[] { 3, 5 }.CopyTo(cpu.Memory, 0x6000));

        // NTADR_A(5, 2) = $2045 -> +1 = $46
        // NTADR_A(3, 5) = $20A3 -> lo = $A3, hi = $20, (short)(sbyte)$A3 = $FFA3, $A3 + 1 = $A4
        Assert.Equal(new byte[] { 0x46, 0x46, 0xA3, 0x20, 0xA3, 0xA3, 0x20, 0xA3, 0xA3, 0xFF, 0xA3, 0x20, 0xA4 }, cpu.Memory[0x6010..0x601D]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Fact]
    public void DuplicatedRuntimeNametableAddressSupportsArithmetic()
    {
        var cpu = ExecuteProgram("""
            byte x = peek(0x6000);
            byte y = peek(0x6001);
            byte cx = peek(0x6002);
            byte cy = peek(0x6003);
            byte delta = peek(0x6004);
            ushort q;
            ushort p = (ushort)((q = NTADR_A(x, y)) + 1);
            ushort q2;
            ushort p2 = (ushort)((q2 = NTADR_A(cx, cy)) + delta);
            ushort q3;
            ushort q4;
            ushort p3 = (ushort)((q4 = q3 = NTADR_A(x, y)) + 1);
            ushort p4 = (ushort)((State.Saved = NTADR_A(cx, cy)) + delta);
            poke(0x6010, (byte)q);
            poke(0x6011, (byte)(q >> 8));
            poke(0x6012, (byte)p);
            poke(0x6013, (byte)(p >> 8));
            poke(0x6014, (byte)q2);
            poke(0x6015, (byte)(q2 >> 8));
            poke(0x6016, (byte)p2);
            poke(0x6017, (byte)(p2 >> 8));
            poke(0x6018, (byte)q3);
            poke(0x6019, (byte)(q3 >> 8));
            poke(0x601A, (byte)q4);
            poke(0x601B, (byte)(q4 >> 8));
            poke(0x601C, (byte)p3);
            poke(0x601D, (byte)(p3 >> 8));
            poke(0x601E, (byte)State.Saved);
            poke(0x601F, (byte)(State.Saved >> 8));
            poke(0x6020, (byte)p4);
            poke(0x6021, (byte)(p4 >> 8));
            test_stop();
            while (true) ;
            static extern void test_stop();
            static class State { public static ushort Saved; }
            """, cpu => new byte[] { 3, 5, 30, 7, 5 }.CopyTo(cpu.Memory, 0x6000));

        // NTADR_A(3, 5) = $20A3 -> +1 = $20A4
        // NTADR_A(30, 7) = $20FE -> +5 = $2103 (carries into high byte)
        Assert.Equal(new byte[]
        {
            0xA3, 0x20, 0xA4, 0x20,
            0xFE, 0x20, 0x03, 0x21,
            0xA3, 0x20, 0xA3, 0x20, 0xA4, 0x20,
            0xFE, 0x20, 0x03, 0x21,
        }, cpu.Memory[0x6010..0x6022]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Fact]
    public void CapturedNametableAssignmentKeepsStoredAndExpressionValues()
    {
        var (cpu, addresses, _) = RunAndRecordPpu("""
            byte x = peek(0x6000), y = peek(0x6001);
            ushort saved = 0;
            vram_adr((ushort)((saved = NTADR_A(x, y)) + 1));
            DrawSaved();
            test_stop();
            while (true) ;

            void DrawSaved() => vram_adr(saved);
            static extern void test_stop();
            """);

        Assert.Equal(new ushort[] { 0x20A4, 0x20A3 }, addresses);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Fact]
    public void ArrayParameterReadPreservesLeftOperand()
    {
        var cpu = ExecuteProgram("""
            byte[] rows = new byte[2];
            rows[0] = 2;
            rows[1] = 6;
            Draw(3, 5, rows);
            test_stop();
            while (true) ;

            static void Draw(byte x, byte y, byte[] rows)
            {
                ushort a1 = NTADR_A(x, (byte)(y + rows[0]));
                byte local = peek(0x6000);
                byte idx = peek(0x6001);
                byte[] alias = rows;
                ushort a2 = NTADR_A(x, (byte)(local + rows[0]));
                ushort a3 = NTADR_A(x, (byte)(rows[0] + rows[1]));
                ushort a4 = NTADR_A(x, (byte)(9 - rows[0]));
                ushort a5 = NTADR_A(x, (byte)(y + rows[idx + 1]));
                ushort a6 = NTADR_A(x, (byte)(y + alias[0]));
                byte s1 = (byte)(y + rows[1]);
                byte s2 = (byte)(9 - rows[0]);
                byte s3 = y;
                byte s4 = (byte)(local + rows[1]);
                poke(0x6010, (byte)a1);
                poke(0x6011, (byte)(a1 >> 8));
                poke(0x6012, (byte)a2);
                poke(0x6013, (byte)(a2 >> 8));
                poke(0x6014, (byte)a3);
                poke(0x6015, (byte)(a3 >> 8));
                poke(0x6016, (byte)a4);
                poke(0x6017, (byte)(a4 >> 8));
                poke(0x6018, (byte)a5);
                poke(0x6019, (byte)(a5 >> 8));
                poke(0x601A, (byte)a6);
                poke(0x601B, (byte)(a6 >> 8));
                poke(0x601C, s1);
                poke(0x601D, s2);
                poke(0x601E, s3);
                poke(0x601F, s4);
            }
            static extern void test_stop();
            """, cpu =>
        {
            cpu.Memory[0x6000] = 4;
            cpu.Memory[0x6001] = 0;
        });

        // a1 = NTADR_A(3, 5+2=7) = $20E3
        // a2 = NTADR_A(3, 4+2=6) = $20C3
        // a3 = NTADR_A(3, 2+6=8) = $2103
        // a4 = NTADR_A(3, 9-2=7) = $20E3
        // a5 = NTADR_A(3, 5+rows[0+1]=11) = $2163
        // a6 = NTADR_A(3, 5+alias[0]=7) = $20E3
        // s1 = 11, s2 = 7, s3 = 5, s4 = 10
        Assert.Equal(new byte[]
        {
            0xE3, 0x20,
            0xC3, 0x20,
            0x03, 0x21,
            0xE3, 0x20,
            0x63, 0x21,
            0xE3, 0x20,
            11, 7, 5, 10,
        }, cpu.Memory[0x6010..0x6020]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Fact]
    public void ArrayParameterReadStoresIntoStructFields()
    {
        var cpu = ExecuteProgram("""
            byte[] rows = new byte[2];
            rows[0] = 7;
            rows[1] = 11;
            Store(5, rows);
            test_stop();
            while (true) ;

            static void Store(byte y, byte[] rows)
            {
                Entry[] entries = new Entry[2];
                entries[0].Value = rows[0];
                entries[0].Extra = 88;
                byte i = peek(0x6000);
                entries[i].Value = rows[1];
                entries[i].Extra = (byte)(y + rows[0]);
                Entry single = default;
                single.Value = rows[1];
                poke(0x6010, entries[0].Value);
                poke(0x6011, entries[0].Extra);
                poke(0x6012, entries[1].Value);
                poke(0x6013, entries[1].Extra);
                poke(0x6014, single.Value);
            }
            static extern void test_stop();
            struct Entry { public byte Value; public byte Extra; }
            """, cpu => cpu.Memory[0x6000] = 1);

        Assert.Equal(new byte[] { 7, 88, 11, 12, 11 }, cpu.Memory[0x6010..0x6015]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Fact]
    public void NametableAddressWithAssignmentArgumentsPreservesValuesAndSideEffects()
    {
        var cpu = ExecuteProgram("""
            byte x = peek(0x6000);
            byte y = peek(0x6001);
            ushort a1 = NTADR_A(x = 9, y);
            byte x1 = x, y1 = y;

            x = peek(0x6000);
            ushort a2 = NTADR_A(x = 9, 5);
            byte x2 = x;

            y = peek(0x6002);
            ushort a3 = NTADR_A(9, y = 5);
            byte y3 = y;

            ushort a4 = NTADR_A(x = 4, y = 6);
            byte x4 = x, y4 = y;

            ushort a5 = NTADR_A(++x, y);
            byte x5 = x, y5 = y;

            ushort a6 = NTADR_A(x, ++y);
            byte x6 = x, y6 = y;

            ushort a7 = NTADR_A(++x, ++y);
            byte x7 = x, y7 = y;

            poke(0x6010, (byte)a1); poke(0x6011, (byte)(a1 >> 8)); poke(0x6012, x1); poke(0x6013, y1);
            poke(0x6014, (byte)a2); poke(0x6015, (byte)(a2 >> 8)); poke(0x6016, x2);
            poke(0x6017, (byte)a3); poke(0x6018, (byte)(a3 >> 8)); poke(0x6019, y3);
            poke(0x601A, (byte)a4); poke(0x601B, (byte)(a4 >> 8)); poke(0x601C, x4); poke(0x601D, y4);
            poke(0x601E, (byte)a5); poke(0x601F, (byte)(a5 >> 8)); poke(0x6020, x5); poke(0x6021, y5);
            poke(0x6022, (byte)a6); poke(0x6023, (byte)(a6 >> 8)); poke(0x6024, x6); poke(0x6025, y6);
            poke(0x6026, (byte)a7); poke(0x6027, (byte)(a7 >> 8)); poke(0x6028, x7); poke(0x6029, y7);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu => new byte[] { 3, 5, 2 }.CopyTo(cpu.Memory, 0x6000));

        // a1 = NTADR_A(9, 5) = $20A9, x=9, y=5
        // a2 = NTADR_A(9, 5) = $20A9, x=9
        // a3 = NTADR_A(9, 5) = $20A9, y=5
        // a4 = NTADR_A(4, 6) = $20C4, x=4, y=6
        // a5 = NTADR_A(5, 6) = $20C5, x=5, y=6
        // a6 = NTADR_A(5, 7) = $20E5, x=5, y=7
        // a7 = NTADR_A(6, 8) = $2106, x=6, y=8
        Assert.Equal(new byte[]
        {
            0xA9, 0x20, 9, 5,
            0xA9, 0x20, 9,
            0xA9, 0x20, 5,
            0xC4, 0x20, 4, 6,
            0xC5, 0x20, 5, 6,
            0xE5, 0x20, 5, 7,
            0x06, 0x21, 6, 8,
        }, cpu.Memory[0x6010..0x602A]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Fact]
    public void StructElementFieldStoreWithAssignmentRhsPreservesIndexAndSideEffects()
    {
        var cpu = ExecuteProgram("""
            Entry[] entries = new Entry[2];
            entries[0].Value = 77;
            entries[0].Extra = 88;
            byte i = peek(0x6000);
            entries[i].Value = ++i;

            byte j = peek(0x6000);
            entries[j].Extra = (j = 5);

            byte k = peek(0x6000);
            State.Counter = 9;
            Entry[] entries2 = new Entry[2];
            entries2[k].Value = ++State.Counter;

            StoreArg(peek(0x6000), 4);

            poke(0x6010, entries[0].Value);
            poke(0x6011, entries[0].Extra);
            poke(0x6012, entries[1].Value);
            poke(0x6013, entries[1].Extra);
            poke(0x6014, i);
            poke(0x6015, j);
            poke(0x6016, entries2[1].Value);
            poke(0x6017, State.Counter);
            test_stop();
            while (true) ;

            static void StoreArg(byte idx, byte val)
            {
                Entry[] local = new Entry[2];
                local[0].Value = 99;
                byte i = idx;
                local[i].Value = ++val;
                poke(0x6018, local[0].Value);
                poke(0x6019, local[1].Value);
                poke(0x601A, val);
            }
            static extern void test_stop();
            struct Entry { public byte Value; public byte Extra; }
            static class State { public static byte Counter; }
            """, cpu => cpu.Memory[0x6000] = 1);

        Assert.Equal(new byte[] { 77, 88, 2, 5, 2, 5, 10, 10, 99, 5, 5 }, cpu.Memory[0x6010..0x601B]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    (Cpu6502 Cpu, List<ushort> Addresses, List<byte> Data) RunAndRecordPpu(string source)
    {
        var addressBytes = new List<byte>();
        var data = new List<byte>();
        var cpu = ExecuteProgram(source, cpu =>
        {
            new byte[] { 3, 5, 2, 1 }.CopyTo(cpu.Memory, 0x6000);
            cpu.WriteBus = (address, value) =>
            {
                cpu.Memory[address] = value;
                if (address == NESConstants.PPU_ADDR)
                    addressBytes.Add(value);
                else if (address == NESConstants.PPU_DATA)
                    data.Add(value);
            };
        });
        return (cpu, addressBytes.Chunk(2).Select(pair => (ushort)(pair[0] << 8 | pair[1])).ToList(), data);
    }

    // Expected results are for NTADR_A(1, 2) = $2041; the other nametables add their offset first.
    static readonly (string Expression, Func<int, int> Evaluate)[] s_operations =
    [
        ("{0} + 32", a => a + 32),
        ("{0} + -1", a => a - 1),
        ("{0} + 0x3C0", a => a + 0x3C0),
        ("{0} - 0x42", a => a - 0x42), // borrows from the high byte
        ("{0} >> 1", a => a >> 1),
        ("{0} >> 8", a => a >> 8),
        ("{0} >> 10", a => a >> 10),
        ("{0} | 0x400", a => a | 0x400),
        ("{0} & 0xFFE0", a => a & 0xFFE0),
        ("{0} ^ 0x400", a => a ^ 0x400),
        ("({0} + 32 - 1) | 0x400", a => (a + 32 - 1) | 0x400),
        ("{0} + y", a => a + 0xF0), // carries into the high byte
        ("{0} - y", a => a - 0xF0),
        ("{0} | y", a => a | 0xF0),
        ("{0} + w", a => a + 0x123),
        ("{0} - w", a => a - 0x123),
        ("{0}", a => a), // control
    ];

    public static TheoryData<string, int> Cases()
    {
        var data = new TheoryData<string, int>();
        foreach (var (expression, evaluate) in s_operations)
            for (int table = 0; table < 4; table++)
                foreach (string coordinates in new[] { "1, 2", "x, 2", "1, z" })
                    data.Add(string.Format(expression, $"NTADR_{"ABCD"[table]}({coordinates})"), evaluate(0x2041 + table * 0x400));
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ArithmeticOnNametableAddressKeepsBothBytes(string expression, int expected)
    {
        var writes = new List<byte>();
        var cpu = ExecuteProgram($$"""
            byte x = peek(0x6000);
            x &= 31;
            // The runtime branches keep the locals real.
            byte y = 0xF0, z = 2;
            ushort w = 0x123, local = NTADR_A(x, 2);
            if (peek(0x6001) != 0) { y = 0; z = 0; w = 0; local = 0; }
            byte[] buf = new byte[1];
            buf[0] = (byte)'B';
            vram_adr((ushort)({{expression}}));
            ushort address = (ushort)({{expression}});
            if (peek(0x6001) != 0) address = 0;
            vram_adr(address);
            vram_adr((ushort)(local + 32)); // control: arithmetic through a local
            poke(0x6100, (byte)({{expression}}));
            vrambuf_put((ushort)({{expression}}), "B");
            vrambuf_put_vert((ushort)({{expression}}), buf, 1);
            poke(0x6101, y);
            poke(0x6102, (byte)w);
            test_stop();
            while (true) ;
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

        byte hi = (byte)(expected >> 8), lo = (byte)expected;
        Assert.Equal(new byte[] { hi, lo, hi, lo, 0x20, 0x61 }, writes);
        Assert.Equal(lo, cpu.Memory[0x6100]);
        Assert.Equal(new byte[] { (byte)(hi | 0x40), lo, 1, (byte)'B', (byte)(hi | 0xC0), lo, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x109]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Theory]
    [InlineData("NTADR_A", 0x20)]
    [InlineData("NTADR_B", 0x24)]
    [InlineData("NTADR_C", 0x28)]
    [InlineData("NTADR_D", 0x2C)]
    public void RuntimeShortCastKeepsBothNametableBytesInWordConsumers(string intrinsic, byte expectedHigh)
    {
        var writes = new List<byte>();
        ExecuteProgram($$"""
            byte x = peek(0x6000);
            x &= 31;
            State.offset = (short){{intrinsic}}(x, 2);
            vram_adr((ushort)State.offset);
            vram_adr((ushort)(short){{intrinsic}}(x, 2));
            short local = (short){{intrinsic}}(x, 2);
            vram_adr((ushort)local);
            vram_adr((ushort)Read(x));
            test_stop();
            while (true) ;

            static extern void test_stop();
            static short Read(byte x) => (short){{intrinsic}}(x, 2);
            static class State { public static short offset; }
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

        Assert.Equal(new byte[]
        {
            expectedHigh, 0x41, expectedHigh, 0x41,
            expectedHigh, 0x41, expectedHigh, 0x41,
        }, writes);
    }

    [Fact]
    public void FoldedShortCastStillKeepsNametableBytes()
    {
        var writes = new List<byte>();
        ExecuteProgram("""
            State.offset = (short)NTADR_A(1, 2);
            vram_adr((ushort)State.offset);
            test_stop();
            while (true) ;

            static extern void test_stop();
            static class State { public static short offset; }
            """, cpu =>
            {
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });

        Assert.Equal(new byte[] { 0x20, 0x41 }, writes);
    }

    [Fact]
    public void DirectRuntimeShortCastCanFillVramBuffers()
    {
        var cpu = ExecuteProgram("""
            byte x = peek(0x6000);
            x &= 31;
            byte[] buf = new byte[1];
            buf[0] = (byte)'B';
            vrambuf_put((ushort)(short)NTADR_A(x, 2), "B");
            vrambuf_put_vert((ushort)(short)NTADR_A(x, 2), buf, 1);
            test_stop();
            while (true) ;

            static extern void test_stop();
            """, cpu => cpu.Memory[0x6000] = 1);

        Assert.Equal(new byte[] { 0x60, 0x41, 1, (byte)'B', 0xE0, 0x41, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x109]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void RuntimeShortCastCanBeFirstBcdAddArgument()
    {
        var writes = new List<byte>();
        var cpu = ExecuteProgram("""
            byte x = peek(0x6000);
            x &= 31;
            vram_adr(bcd_add((ushort)(short)NTADR_A(x, 2), 1));
            test_stop();
            while (true) ;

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

        Assert.Equal(new byte[] { 0x20, 0x42 }, writes);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void RuntimeByteOffsetAfterShortCastPreservesNametableCarry()
    {
        var writes = new List<byte>();
        var cpu = ExecuteProgram("""
            byte x = peek(0x6000);
            x &= 31;
            byte y = peek(0x6001);
            vram_adr((ushort)((short)NTADR_A(x, 2) + y));
            test_stop();
            while (true) ;

            static extern void test_stop();
            """, cpu =>
            {
                cpu.Memory[0x6000] = 1;
                cpu.Memory[0x6001] = 0xC0;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });

        Assert.Equal(new byte[] { 0x21, 0x01 }, writes);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void AddingAfterNametableShiftKeepsSoftwareStackBalanced()
    {
        var writes = new List<byte>();
        var cpu = ExecuteProgram("""
            byte y = peek(0x6000);
            vram_adr((ushort)((NTADR_A(1, y) >> 8) + 1));
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu =>
            {
                cpu.Memory[0x6000] = 2;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });

        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(new byte[] { 0, 0x21 }, writes);
    }

    [Fact]
    public void VramBufferWidensByteAddressFromNametableShift()
    {
        var cpu = ExecuteProgram("""
            byte y = peek(0x6000);
            byte[] buf = new byte[1];
            buf[0] = (byte)'B';
            vrambuf_put((byte)(NTADR_A(1, y) >> 8), "B");
            vrambuf_put_vert((byte)(NTADR_A(1, y) >> 8), buf, 1);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu => cpu.Memory[0x6000] = 2);

        Assert.Equal(new byte[] { 0x40, 0x20, 1, (byte)'B', 0xC0, 0x20, 1, (byte)'B', 0xFF }, cpu.Memory[0x100..0x109]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }
}
