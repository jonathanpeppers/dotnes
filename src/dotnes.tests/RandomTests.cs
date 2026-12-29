using dotnes;
using dotnes.ObjectModel;
using Xunit.Abstractions;

namespace dotnes.tests;

public class RandomTests : ExecutionTests
{
    public RandomTests(ITestOutputHelper output) : base(output) { }

    [Fact]
    public void Rand16_Returns16Bit()
    {
        // rand() returns ushort (16-bit) in A:X
        var bytes = GetProgramBytes(
            """
            ushort r = rand16();
            pal_col(0, (byte)r);
            ppu_on_all();
            while (true) ;
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        _logger.WriteLine($"Rand16_Returns16Bit hex: {hex}");

        // Should contain JSR to rand subroutine and store 16-bit result
        // The rand label resolves to a JSR target; verify the full JSR + STA pattern
        Assert.Matches("20[0-9A-F]{4}", hex); // JSR to some address
        // After rand() returns, the 16-bit result (A:X) should be stored to a local
        // STA $0325 (low byte) + STX $0326 (high byte) for a ushort local
        Assert.Contains("8D2503", hex); // STA $0325
        Assert.Contains("8E2603", hex); // STX $0326
    }

    [Fact]
    public void Rand16_ByteTruncation()
    {
        // (byte)rand16() should truncate 16-bit result to 8-bit (just use A, discard X)
        var bytes = GetProgramBytes(
            """
            byte r = (byte)rand16();
            pal_col(0, r);
            ppu_on_all();
            while (true) ;
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        _logger.WriteLine($"Rand16_ByteTruncation hex: {hex}");

        // Should contain JSR to rand and STA for storing byte local (A only, X discarded)
        Assert.Matches("20[0-9A-F]{4}", hex); // JSR to rand
        Assert.Contains("8D2503", hex); // STA $0325 (byte local)
    }

    [Fact]
    public void SRand_AcceptsUshort()
    {
        // srand(ushort seed) should accept a 16-bit seed value
        var bytes = GetProgramBytes(
            """
            srand(42);
            ppu_on_all();
            while (true) ;
            """);
        Assert.NotNull(bytes);
        Assert.NotEmpty(bytes);

        var hex = Convert.ToHexString(bytes);
        _logger.WriteLine($"SRand_AcceptsUshort hex: {hex}");

        // Should contain LDA #42 (0x2A) and JSR to srand
        Assert.Contains("A92A", hex); // LDA #$2A (42, low byte of seed)
        Assert.Matches("20[0-9A-F]{4}", hex); // JSR to srand
    }

    [Fact]
    public void Rand_MatchesRand8ForSameSeed()
    {
        // The program calls only rand(), so rand8() has to be linked because of it
        var rand = RandomSequence("rand");

        Assert.Equal(RandomSequence("rand8"), rand);
        Assert.Equal(rand.Length, rand.Distinct().Count());
    }

    [Fact]
    public void Rand_AndRand8ShareTheSeed()
    {
        var cpu = ExecuteProgram(
            """
            set_rand(42);
            poke(0x6000, rand());
            poke(0x6001, rand8());
            poke(0x6002, rand());
            test_stop();
            while (true) ;
            static extern void test_stop();
            """);
        Assert.Equal(RandomSequence("rand8"), cpu.Memory[0x6000..0x6003]);
    }

    [Fact]
    public void Rand_UserMethodNamedRand8IsKept()
    {
        byte expected = RandomSequence("rand8")[0];
        var cpu = ExecuteProgram(
            """
            set_rand(42);
            poke(0x6000, rand());
            poke(0x6001, rand8());
            test_stop();
            while (true) ;
            static extern void test_stop();
            static byte rand8() => 7;
            """);
        Assert.NotEqual(7, expected);
        Assert.Equal(expected, cpu.Memory[0x6000]);
        Assert.Equal(7, cpu.Memory[0x6001]);
    }

    byte[] RandomSequence(string method)
    {
        var cpu = ExecuteProgram(
            $$"""
            set_rand(42);
            poke(0x6000, {{method}}());
            poke(0x6001, {{method}}());
            byte value = {{method}}();
            poke(0x6002, value);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """);
        return cpu.Memory[0x6000..0x6003];
    }

    [Fact]
    public void Rand_UserMethodWithSameNameIsKept()
    {
        var cpu = ExecuteProgram(
            """
            poke(0x6000, rand());
            test_stop();
            while (true) ;
            static extern void test_stop();
            static byte rand() => 7;
            """);
        Assert.Equal(7, cpu.Memory[0x6000]);
    }
}
