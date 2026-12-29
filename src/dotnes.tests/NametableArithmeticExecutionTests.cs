using Xunit.Abstractions;

namespace dotnes.tests;

public class NametableArithmeticExecutionTests(ITestOutputHelper output) : ExecutionTests(output)
{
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
