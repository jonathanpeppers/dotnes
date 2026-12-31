using dotnes.ObjectModel;
using Xunit.Abstractions;

namespace dotnes.tests;

public class StructWordFieldTests(ITestOutputHelper output) : ExecutionTests(output)
{
    // The program reads 0x41 from 0x6000 and 1 from 0x6001.
    const string Declarations = """
        static extern void test_stop();
        static ushort Word(byte value) => (ushort)(0x2000 + value);
        struct Entry { public ushort Value; }
        struct Cursor { public byte Column; public ushort Address; public byte Row; public short Offset; }
        """;

    [Theory]
    // Values that can be stored in a word field.
    [InlineData("c.Address = 0x2041; vram_adr(c.Address);", 0x2041)]
    [InlineData("c.Address = 5; vram_adr(c.Address);", 0x0005)]
    [InlineData("ushort a = 0x2041; if (peek(0x6001) == 0) a = 0x1234; c.Address = a; vram_adr(c.Address);", 0x2041)]
    [InlineData("byte low = peek(0x6000); c.Address = low; vram_adr(c.Address);", 0x0041)]
    [InlineData("c.Address = peek(0x6000); vram_adr(c.Address);", 0x0041)]
    [InlineData("c.Address = Word(peek(0x6000)); vram_adr(c.Address);", 0x2041)]
    [InlineData("c.Address = NTADR_A(1, 2); vram_adr(c.Address);", 0x2041)]
    [InlineData("byte x = peek(0x6001); c.Address = NTADR_A(x, 2); vram_adr(c.Address);", 0x2041)]
    [InlineData("c = new Cursor { Address = 0x2041 }; vram_adr(c.Address);", 0x2041)]
    [InlineData("c = new Cursor { Column = 7, Address = 0x2041, Row = 9 }; vram_adr(c.Address);", 0x2041)]
    [InlineData("c.Offset = -2; vram_adr((ushort)c.Offset);", 0xFFFE)]
    [InlineData("sbyte s = -2; c.Offset = s; vram_adr((ushort)c.Offset);", 0xFFFE)]
    [InlineData("ushort a = Word(peek(0x6000)); c.Address = (byte)a; vram_adr(c.Address);", 0x0041)]
    // Code that reads a word field.
    [InlineData("c.Address = 0x2041; ushort copy = c.Address; vram_adr(copy);", 0x2041)]
    [InlineData("c.Address = 0x20FF; vram_adr((ushort)(c.Address + 1));", 0x2100)]
    [InlineData("c.Address = 0x2100; vram_adr((ushort)(c.Address - 1));", 0x20FF)]
    [InlineData("c.Address = 0x20FF; c.Address = (ushort)(c.Address + 2); vram_adr(c.Address);", 0x2101)]
    [InlineData("ushort a = Word(255); c.Address = 0x0102; vram_adr((ushort)(c.Address + a));", 0x2201)]
    [InlineData("byte b = peek(0x6000); c.Address = 0x20FF; vram_adr((ushort)(c.Address + b));", 0x2140)]
    [InlineData("c.Column = 0x41; c.Address = 0x20FF; vram_adr((ushort)(c.Address + c.Column));", 0x2140)]
    [InlineData("c.Address = 0x2041; vram_adr((ushort)(c.Address | 0x0400));", 0x2441)]
    [InlineData("c.Address = 0x2041; if (c.Address == 0x2041) vram_adr(1); else vram_adr(2);", 1)]
    [InlineData("c.Address = 0x2041; if (c.Address == 0x1041) vram_adr(1); else vram_adr(2);", 2)]
    [InlineData("c.Address = 0x2041; if (c.Address > 0x1FFF) vram_adr(1); else vram_adr(2);", 1)]
    [InlineData("c.Offset = -2; if (c.Offset < 1) vram_adr(1); else vram_adr(2);", 1)]
    [InlineData("Cursor d = default; d.Address = 0x2041; c.Address = d.Address; vram_adr(c.Address);", 0x2041)]
    [InlineData("c.Address = 0x2041; vram_adr((byte)c.Address);", 0x0041)]
    [InlineData("c.Address = 0x2041; vram_adr((byte)(c.Address >> 8));", 0x0020)]
    [InlineData("c.Address = 0x0102; ushort a = Word(255); vram_adr((ushort)(a - c.Address));", 0x1FFD)]
    [InlineData("c.Address = 0x0102; vram_adr((ushort)(Word(255) + c.Address));", 0x2201)]
    [InlineData("c.Address = 0x0102; vram_adr((ushort)(peek(0x6000) + c.Address));", 0x0143)]
    // Neighbouring byte fields.
    [InlineData("c.Column = 1; c.Row = 2; c.Offset = 0x7777; c.Address = 0x2041; vram_adr(c.Row);", 2)]
    [InlineData("c.Column = 1; c.Row = 2; c.Offset = 0x7777; c.Address = 0x2041; vram_adr(c.Column);", 1)]
    public void Local(string body, int expected) => AssertAddress($"Cursor c = default; {body}", expected);

    [Theory]
    [InlineData("a[1].Address = 0x2041; vram_adr(a[1].Address);", 0x2041)]
    [InlineData("a[i].Address = 0x2041; vram_adr(a[i].Address);", 0x2041)]
    [InlineData("a[i].Address = 0x2041; vram_adr(a[1].Address);", 0x2041)]
    [InlineData("a[1].Address = 0x2041; vram_adr(a[i].Address);", 0x2041)]
    [InlineData("a[i].Address = 5; vram_adr(a[1].Address);", 0x0005)]
    [InlineData("ushort v = Word(peek(0x6000)); a[i].Address = v; vram_adr(a[1].Address);", 0x2041)]
    [InlineData("ushort v = Word(peek(0x6000)); a[1].Address = v; vram_adr(a[i].Address);", 0x2041)]
    [InlineData("a[i].Address = Word(peek(0x6000)); vram_adr(a[1].Address);", 0x2041)]
    [InlineData("a[i].Address = peek(0x6000); vram_adr(a[1].Address);", 0x0041)]
    [InlineData("a[i].Address = NTADR_A(1, 2); vram_adr(a[1].Address);", 0x2041)]
    [InlineData("a[i].Address = NTADR_A(i, 2); vram_adr(a[1].Address);", 0x2041)]
    [InlineData("a[1].Address = NTADR_A(i, 2); vram_adr(a[1].Address);", 0x2041)]
    [InlineData("ushort v = Word(peek(0x6000)); a[i].Address = (byte)v; vram_adr(a[1].Address);", 0x0041)]
    [InlineData("a[i].Offset = -2; vram_adr((ushort)a[1].Offset);", 0xFFFE)]
    [InlineData("a[i].Address = 0x20FF; vram_adr((ushort)(a[i].Address + 1));", 0x2100)]
    [InlineData("a[i].Address = 0x20FF; a[i].Address = (ushort)(a[i].Address + 1); vram_adr(a[1].Address);", 0x2100)]
    [InlineData("a[1].Address = 0x20FF; a[1].Address = (ushort)(a[1].Address + 1); vram_adr(a[i].Address);", 0x2100)]
    [InlineData("a[0].Address = 0x0102; a[1].Address = 0x20FF; vram_adr((ushort)(a[0].Address + a[1].Address));", 0x2201)]
    [InlineData("a[i].Address = 0x2041; if (a[i].Address == 0x2041) vram_adr(1); else vram_adr(2);", 1)]
    [InlineData("a[i].Address = 0x2041; ushort copy = a[i].Address; vram_adr(copy);", 0x2041)]
    [InlineData("a[0].Row = 1; a[2].Column = 2; a[i].Address = 0x2041; vram_adr((ushort)(a[0].Row + a[2].Column));", 3)]
    public void ArrayElement(string body, int expected) =>
        AssertAddress($"Cursor[] a = new Cursor[3]; byte i = peek(0x6001); {body}", expected);

    [Theory]
    [InlineData("Cursor c = default; c.Column = 5; c.Column = (byte)(c.Column + 1); vram_adr(c.Column);", 6)]
    [InlineData("Cursor c = default; Cursor d = default; d.Column = 5; c.Column = d.Column; vram_adr(c.Column);", 5)]
    [InlineData("Cursor[] a = new Cursor[3]; a[1].Column = 5; a[1].Column = (byte)(a[1].Column + 1); vram_adr(a[1].Column);", 6)]
    public void ByteFieldReadInItsOwnStore(string body, int expected) => AssertAddress(body, expected);

    [Fact]
    public void ValueHeldAcrossAStoreIsReported()
    {
        var ex = Assert.Throws<TranspileException>(() => AssertAddress(
            "ushort a = Word(255); Cursor c = default; c.Address = 0x0102; vram_adr((ushort)(a - c.Address));", 0x1FFD));
        Assert.Contains("needs materialized operands", ex.Message);
    }

    [Theory]
    // The operand of an addition of a word field that is computed first
    [InlineData("vram_adr((ushort)(c.Address + 1 + peek(0x6000)));")]
    [InlineData("vram_adr((ushort)(c.Address - 1 + Word(peek(0x6000))));")]
    [InlineData("vram_adr((ushort)(peek(0x6000) + (c.Address + 1)));")]
    public void NestedArithmeticWithAComputedOperandIsReported(string body)
    {
        var ex = Assert.Throws<TranspileException>(() => AssertAddress($"Cursor c = default; c.Address = 0x20FF; {body}", 0));
        Assert.Contains("needs materialized operands", ex.Message);
    }

    [Theory]
    [InlineData("byte b = peek(0x6000); vram_adr((ushort)(c.Address + 1 + b));", 0x2141)]
    [InlineData("vram_adr((ushort)(c.Address + 1 + 0x100));", 0x2200)]
    [InlineData("vram_adr((ushort)((ushort)(c.Address + 1) + peek(0x6000)));", 0x2141)]
    [InlineData("c.Column = 0x41; vram_adr((ushort)(c.Address + 1 + c.Column));", 0x2141)]
    [InlineData("ushort sum = (ushort)(c.Address + 1); vram_adr((ushort)(sum + peek(0x6000)));", 0x2141)]
    public void NestedArithmetic(string body, int expected) =>
        AssertAddress($"Cursor c = default; c.Address = 0x20FF; {body}", expected);

    [Theory]
    [InlineData("Entry[] a = new Entry[128]; byte i = 127; a[i].Value = Word(peek(0x6000)); vram_adr(a[127].Value);", 0x2041)]
    [InlineData("Entry[] a = new Entry[128]; byte i = 127; a[127].Value = 0x2041; vram_adr(a[i].Value);", 0x2041)]
    [InlineData("Entry[] a = new Entry[129]; a[128].Value = 0x2041; vram_adr(a[128].Value);", 0x2041)]
    public void LargeArrayElement(string body, int expected) => AssertAddress(body, expected);

    [Theory]
    [InlineData("a[i].Value = 0x2041; vram_adr(a[128].Value);")]
    [InlineData("a[128].Value = 0x2041; vram_adr(a[i].Value);")]
    public void VariableIndexInAnArrayWithOffsetsOver255IsReported(string body)
    {
        var ex = Assert.Throws<TranspileException>(() => AssertAddress($"Entry[] a = new Entry[129]; byte i = 128; {body}", 0));
        Assert.Contains("too large for a variable index", ex.Message);
    }

    [Fact]
    public void MethodAndCallArguments()
    {
        AssertAddress("Draw(peek(0x6001)); static void Draw(byte x) { Cursor c = default; c.Address = NTADR_A(x, 2); vram_adr(c.Address); }", 0x2041);
        AssertAddress("Cursor c = default; c.Address = 0x6010; poke(c.Address, 0x41); vram_adr(peek(0x6010));", 0x0041);
    }

    void AssertAddress(string body, int expected)
    {
        var addresses = new List<byte>();
        var cpu = ExecuteProgram($"{body}\ntest_stop();\nwhile (true) ;\n{Declarations}", cpu =>
        {
            cpu.Memory[0x6000] = 0x41;
            cpu.Memory[0x6001] = 1;
            cpu.WriteBus = (address, value) =>
            {
                cpu.Memory[address] = value;
                if (address == NESConstants.PPU_ADDR)
                    addresses.Add(value);
            };
        });

        Assert.Equal(new[] { (byte)(expected >> 8), (byte)expected }, addresses);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }
}
