using dotnes;
using dotnes.ObjectModel;
using Xunit.Abstractions;

namespace dotnes.tests;

public class ExceptionsTests : ExecutionTests
{
    public ExceptionsTests(ITestOutputHelper output) : base(output) { }

    [Fact]
    public void TryFinally()
    {
        // try/finally inlines both blocks sequentially — no exception handling needed on the NES.
        // The leave/endfinally opcodes fall through when the code is linear.
        AssertProgram(
            csharpSource:
                """
                pal_col(0, 0x02);
                try
                {
                    pal_col(1, 0x14);
                }
                finally
                {
                    pal_col(2, 0x20);
                }
                ppu_on_all();
                while (true) ;
                """,
            expectedAssembly:
                """
                A900    ; LDA #$00
                208385  ; JSR pusha
                A902    ; LDA #$02
                203E82  ; JSR pal_col
                A901    ; LDA #$01
                208385  ; JSR pusha
                A914    ; LDA #$14
                203E82  ; JSR pal_col
                A902    ; LDA #$02
                208385  ; JSR pusha
                A920    ; LDA #$20
                203E82  ; JSR pal_col
                208982  ; JSR ppu_on_all
                4C2185  ; JMP (infinite loop)
                """);
    }

    [Fact]
    public void TryCatch_Throws()
    {
        // try/catch must still be rejected — the NES has no exception handling.
        var ex = Assert.Throws<TranspileException>(() =>
            GetProgramBytes(
                """
                try
                {
                    ppu_on_all();
                }
                catch
                {
                    ppu_off();
                }
                while (true) ;
                """));
        Assert.Contains("try/catch", ex.Message);
    }

    [Fact]
    public void FinallyPreservesFoldedAddressAndToneArguments()
    {
        var ppuWrites = new List<byte>();
        var cpu = ExecuteProgram("""
            ushort address;
            try
            {
                poke(0x6100, 1);
            }
            finally
            {
                address = NTADR_A(1, 2);
                apu_play_tone(PulseChannel.Pulse1, 0x0180, APUDuty.Duty25, 10);
            }
            vram_adr(address);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu => cpu.WriteBus = (address, value) =>
            {
                if (address == NESConstants.PPU_ADDR)
                    ppuWrites.Add(value);
                cpu.Memory[address] = value;
            });

        Assert.Equal(new byte[] { 0x20, 0x41 }, ppuWrites);
        Assert.Equal(0x7A, cpu.Memory[0x4000]);
        Assert.Equal(0x80, cpu.Memory[0x4002]);
        Assert.Equal(0x01, cpu.Memory[0x4003]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void FinallyMemoryCallsUseHandlerOperands()
    {
        var cpu = ExecuteProgram("""
            try
            {
                poke(0x6000, 0x2A);
            }
            finally
            {
                byte value = peek(0x6000);
                poke(0x6001, value);
            }
            test_stop();
            while (true) ;
            static extern void test_stop();
            """);

        Assert.Equal(0x2A, cpu.Memory[0x6001]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void FinallyCanPassPreTryArrayToHelper()
    {
        var cpu = ExecuteProgram("""
            byte[] data = new byte[8];
            data[3] = 42;
            try
            {
                poke(0x6000, 17);
            }
            finally
            {
                Read(data);
            }
            test_stop();
            while (true) ;
            static extern void test_stop();
            static void Read(byte[] data) { poke(0x6001, data[3]); }
            """);

        Assert.Equal(new byte[] { 17, 42 }, cpu.Memory[0x6000..0x6002]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void FinallyArrayBindingIsAvailableAfterContinuation()
    {
        var cpu = ExecuteProgram("""
            byte[] data;
            try
            {
                poke(0x6000, 17);
            }
            finally
            {
                data = new byte[8];
                data[3] = 42;
            }
            poke(0x6001, data[3]);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """);

        Assert.Equal(new byte[] { 17, 42 }, cpu.Memory[0x6000..0x6002]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void FinallyNumericRangeAnalysisIncludesHandlerStores()
    {
        var cpu = ExecuteProgram("""
            try
            {
                poke(0x6000, 17);
            }
            finally
            {
                int value = peek(0x6002);
                poke(0x6001, (byte)value);
            }
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu => cpu.Memory[0x6002] = 42);

        Assert.Equal(new byte[] { 17, 42 }, cpu.Memory[0x6000..0x6002]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void FinallyNumericRangeAnalysisRejectsWideHandlerArithmetic()
    {
        var exception = Assert.Throws<TranspileException>(() => GetProgramBytes("""
            try
            {
                poke(0x6000, 17);
            }
            finally
            {
                int value = peek(0x6002);
                int product = value * 300;
                poke(0x6001, (byte)product);
            }
            while (true) ;
            """));

        Assert.Contains("cannot be proven to fit", exception.Message);
    }

    [Fact]
    public void NestedFinallyExitIsDiagnosed()
    {
        var exception = Assert.Throws<TranspileException>(() => GetProgramBytes("""
            byte value = 0;
            while (value < 1)
            {
                try
                {
                    try
                    {
                        break;
                    }
                    finally
                    {
                        poke(0x6000, 1);
                    }
                }
                finally
                {
                    poke(0x6001, 2);
                }
            }
            while (true) ;
            """));

        Assert.Contains("exits nested try/finally regions", exception.Message);
    }
}
