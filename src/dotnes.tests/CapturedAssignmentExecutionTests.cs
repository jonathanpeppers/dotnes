using Xunit.Abstractions;

namespace dotnes.tests;

public class CapturedAssignmentExecutionTests(ITestOutputHelper output) : ExecutionTests(output)
{
    const ushort PpuAddr = 0x2006;

    [Fact]
    public void CapturedByteAssignedFromPeekIsSeenByLocalFunction()
    {
        var cpu = ExecuteProgram(
            """
            byte color = 0;
            color = peek(0x6000);
            Draw();
            test_stop(); while (true);
            static extern void test_stop();
            void Draw() => poke(0x6100, color);
            """,
            cpu => cpu.Memory[0x6000] = 0x2A);
        Assert.Equal(0x2A, cpu.Memory[0x6100]);
    }

    [Fact]
    public void CapturedWordAssignedFromMethodIsSeenByLocalFunction()
    {
        var writes = new List<byte>();
        ExecuteProgram(
            """
            ushort address = 0;
            address = NextAddress();
            Draw();
            test_stop(); while (true);
            static extern void test_stop();
            void Draw() => vram_adr(address);
            static ushort NextAddress() => 0x2041;
            """,
            cpu => cpu.WriteBus = (address, value) =>
            {
                if (address == PpuAddr)
                    writes.Add(value);
                cpu.Memory[address] = value;
            });
        Assert.Equal(new byte[] { 0x20, 0x41 }, writes.ToArray()[^2..]);
    }

    [Fact]
    public void CapturedWordInitializedWithFoldedNTADRIsSeenByLocalFunction()
    {
        var writes = new List<byte>();
        ExecuteProgram(
            """
            ushort address = NTADR_A(1, 2);
            Draw();
            test_stop(); while (true);
            static extern void test_stop();
            void Draw() => vram_adr(address);
            """,
            cpu => cpu.WriteBus = (address, value) =>
            {
                if (address == PpuAddr)
                    writes.Add(value);
                cpu.Memory[address] = value;
            });
        Assert.Equal(new byte[] { 0x20, 0x41 }, writes.ToArray()[^2..]);
    }

    [Fact]
    public void CapturedWordAssignedRuntimeNTADRIsSeenByLocalFunction()
    {
        var writes = new List<byte>();
        ExecuteProgram(
            """
            byte x = peek(0x6000);
            ushort address = 0;
            address = NTADR_A(x, 2);
            Draw();
            test_stop(); while (true);
            static extern void test_stop();
            void Draw() => vram_adr(address);
            """,
            cpu =>
            {
                cpu.Memory[0x6000] = 3;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == PpuAddr)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });
        Assert.Equal(new byte[] { 0x20, 0x43 }, writes.ToArray()[^2..]);
    }

    [Fact]
    public void CapturedFieldStoreAfterLocalFunctionCallTargetsArrayElement()
    {
        var cpu = ExecuteProgram(
            """
            byte color = 0x11;
            Actor[] actors = new Actor[2];
            Draw();
            actors[0].color = 42;
            Draw();
            test_stop(); while (true);
            static extern void test_stop();
            void Draw() => poke(0x6100, color);
            struct Actor { public byte color; }
            """);
        Assert.Equal(0x11, cpu.Memory[0x6100]);
    }

    [Fact]
    public void CapturedWordAssignedNarrowedFoldedNTADRZeroExtends()
    {
        var writes = new List<byte>();
        ExecuteProgram(
            """
            ushort address = (byte)NTADR_A(1, 2);
            Draw();
            test_stop(); while (true);
            static extern void test_stop();
            void Draw() => vram_adr(address);
            """,
            cpu => cpu.WriteBus = (address, value) =>
            {
                if (address == PpuAddr)
                    writes.Add(value);
                cpu.Memory[address] = value;
            });
        Assert.Equal(new byte[] { 0x00, 0x41 }, writes.ToArray()[^2..]);
    }

    [Fact]
    public void CapturedWordAssignedNarrowedRuntimeNTADRZeroExtends()
    {
        var writes = new List<byte>();
        ExecuteProgram(
            """
            byte x = peek(0x6000);
            ushort address = 0;
            address = (byte)NTADR_A(x, 2);
            Draw();
            test_stop(); while (true);
            static extern void test_stop();
            void Draw() => vram_adr(address);
            """,
            cpu =>
            {
                cpu.Memory[0x6000] = 3;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == PpuAddr)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });
        Assert.Equal(new byte[] { 0x00, 0x43 }, writes.ToArray()[^2..]);
    }
}
