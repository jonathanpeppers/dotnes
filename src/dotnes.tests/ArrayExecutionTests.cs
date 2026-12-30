using dotnes.ObjectModel;
using Xunit.Abstractions;

namespace dotnes.tests;

public class ArrayExecutionTests(ITestOutputHelper output) : ExecutionTests(output)
{
    [Fact]
    public void ArrayParameterReadsConsumedImmediatelyDoNotExhaustRam()
    {
        var writes = new List<byte>();
        string calls = string.Concat(Enumerable.Repeat("vram_put(rows[0]);\n", 12));
        var cpu = ExecuteProgram($$"""
            byte[] rows = new byte[1232];
            rows[0] = 0x5A;
            Draw(rows);
            test_stop();
            while (true) ;

            static void Draw(byte[] rows)
            {
                {{calls}}
            }
            static extern void test_stop();
            """, cpu => cpu.WriteBus = (address, value) =>
        {
            if (address == NESConstants.PPU_DATA)
                writes.Add(value);
            cpu.Memory[address] = value;
        });

        Assert.Equal(Enumerable.Repeat((byte)0x5A, 12), writes);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData("NTADR_A", 0x20)]
    [InlineData("NTADR_B", 0x24)]
    [InlineData("NTADR_C", 0x28)]
    [InlineData("NTADR_D", 0x2C)]
    public void NametableAddressStoredInWordArray(string intrinsic, byte high)
    {
        // Cover constant/runtime indexes and coordinates, with pending and stored array references.
        for (int variant = 0; variant < 8; variant++)
        {
            bool runtimeIndex = (variant & 1) != 0;
            bool runtimeCoordinates = (variant & 2) != 0;
            bool storedArray = (variant & 4) != 0;
            string index = runtimeIndex ? "index" : "1";
            string column = runtimeCoordinates ? "column" : "1";
            var writes = new List<byte>();
            var cpu = ExecuteProgram($$"""
                byte index = peek(0x6000);
                index &= 31;
                byte column = peek(0x6001);
                column &= 31;
                ushort[] rows = new ushort[2];
                {{(storedArray ? "rows[0] = 0x1234;" : "")}}
                rows[{{index}}] = {{intrinsic}}({{column}}, 2);
                vram_adr(rows[{{index}}]);
                {{(storedArray ? "vram_adr(rows[0]);" : "")}}
                test_stop();
                while (true) ;
                static extern void test_stop();
                """, cpu =>
                {
                    cpu.Memory[0x6000] = 1;
                    cpu.Memory[0x6001] = 1;
                    cpu.WriteBus = (address, value) =>
                    {
                        if (address == NESConstants.PPU_ADDR)
                            writes.Add(value);
                        cpu.Memory[address] = value;
                    };
                });

            byte[] expected = storedArray ? [high, 0x41, 0x12, 0x34] : [high, 0x41];
            Assert.Equal(expected, writes);
            Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        }
    }

    [Theory]
    [InlineData(0, 3, 4, 0x83)]
    [InlineData(1, 5, 6, 0xC5)]
    public void RuntimeNametableCoordinatesAndArrayIndexAreIndependent(byte index, byte column, byte row, byte low)
    {
        var writes = new List<byte>();
        var cpu = ExecuteProgram("""
            byte index = peek(0x6000);
            index &= 1;
            byte column = peek(0x6001);
            column &= 31;
            byte row = peek(0x6002);
            row &= 31;
            ushort[] rows = new ushort[2];
            rows[index] = NTADR_B(column, row);
            vram_adr(rows[index]);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu =>
            {
                cpu.Memory[0x6000] = index;
                cpu.Memory[0x6001] = column;
                cpu.Memory[0x6002] = row;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });
        Assert.Equal(new byte[] { 0x24, low }, writes);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void NametableWordArrayStoreUsesByteArrayElementAsColumn()
    {
        var writes = new List<byte>();
        var cpu = ExecuteProgram("""
            byte[] columns = [3, 4];
            byte index = peek(0x6000);
            index &= 1;
            ushort[] rows = new ushort[2];
            rows[index] = NTADR_A(columns[index], 2);
            vram_adr(rows[index]);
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
        Assert.Equal(new byte[] { 0x20, 0x44 }, writes);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void NametableWordArrayStoreCapturesIndexBeforeCoordinateAssignment()
    {
        var writes = new List<byte>();
        var cpu = ExecuteProgram("""
            byte index = peek(0x6000);
            index &= 1;
            ushort[] rows = new ushort[2];
            rows[0] = 0x1234;
            rows[1] = 0x5678;
            rows[index] = NTADR_A(index = 1, 2);
            vram_adr(rows[0]);
            vram_adr(rows[1]);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu =>
            {
                cpu.Memory[0x6000] = 0;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });
        Assert.Equal(new byte[] { 0x20, 0x41, 0x56, 0x78 }, writes);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData("0x2041", 0, 0x20, 0x41)]
    [InlineData("value", 0, 0x20, 0x41)]
    [InlineData("value", 1, 0x24, 0x62)]
    [InlineData("Address()", 0, 0x20, 0x41)]
    public void WordArrayStoresStillPreserveOtherWordValues(string expression, byte branch, byte high, byte low)
    {
        var writes = new List<byte>();
        var cpu = ExecuteProgram($$"""
            ushort value = 0x2041;
            if (peek(0x6000) != 0) value = 0x2462;
            ushort[] rows = new ushort[2];
            rows[1] = {{expression}};
            vram_adr(rows[1]);
            test_stop();
            while (true) ;
            static ushort Address() => 0x2041;
            static extern void test_stop();
            """, cpu =>
            {
                cpu.Memory[0x6000] = branch;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });
        Assert.Equal(new byte[] { high, low }, writes);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NametableWordArrayAssignmentExpressionPreservesValue(bool runtimeIndex, bool runtimeCoordinates)
    {
        var writes = new List<byte>();
        var cpu = ExecuteProgram($$"""
            byte index = peek(0x6000);
            index &= 1;
            byte column = peek(0x6001);
            column &= 31;
            ushort[] rows = new ushort[2];
            vram_adr(rows[{{(runtimeIndex ? "index" : "1")}}] = NTADR_A({{(runtimeCoordinates ? "column" : "1")}}, 2));
            vram_adr(rows[{{(runtimeIndex ? "index" : "1")}}]);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu =>
            {
                cpu.Memory[0x6000] = 1;
                cpu.Memory[0x6001] = 1;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });
        Assert.Equal(new byte[] { 0x20, 0x41, 0x20, 0x41 }, writes);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NametableAddressStoredInStaticFieldWordArray(bool runtimeIndex, bool runtimeCoordinates)
    {
        string index = runtimeIndex ? "index" : "1";
        var writes = new List<byte>();
        var cpu = ExecuteProgram($$"""
            byte index = peek(0x6000);
            index &= 1;
            byte column = peek(0x6001);
            column &= 31;
            State.rows[0] = 0x1234;
            State.rows[{{index}}] = NTADR_A({{(runtimeCoordinates ? "column" : "1")}}, 2);
            // Read back with constant indexes; this test covers the NTADR store.
            vram_adr(State.rows[1]);
            vram_adr(State.rows[0]);
            test_stop();
            while (true) ;
            static extern void test_stop();
            static class State { public static ushort[] rows = new ushort[2]; }
            """, cpu =>
            {
                cpu.Memory[0x6000] = 1;
                cpu.Memory[0x6001] = 1;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });
        Assert.Equal(new byte[] { 0x20, 0x41, 0x12, 0x34 }, writes);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NametableWordArrayAssignmentThroughWordStaticFieldPreservesValue(bool runtimeIndex, bool runtimeCoordinates)
    {
        string index = runtimeIndex ? "index" : "1";
        var writes = new List<byte>();
        var cpu = ExecuteProgram($$"""
            byte index = peek(0x6000);
            index &= 1;
            byte column = peek(0x6001);
            column &= 31;
            ushort[] rows = new ushort[2];
            rows[{{index}}] = State.address = NTADR_A({{(runtimeCoordinates ? "column" : "1")}}, 2);
            vram_adr(rows[{{index}}]);
            vram_adr(State.address);
            test_stop();
            while (true) ;
            static extern void test_stop();
            static class State { public static ushort address; }
            """, cpu =>
            {
                cpu.Memory[0x6000] = 1;
                cpu.Memory[0x6001] = 1;
                cpu.WriteBus = (address, value) =>
                {
                    if (address == NESConstants.PPU_ADDR)
                        writes.Add(value);
                    cpu.Memory[address] = value;
                };
            });
        Assert.Equal(new byte[] { 0x20, 0x41, 0x20, 0x41 }, writes);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    List<byte> RunPpuWrites(string source, Action<Cpu6502>? initialize = null)
    {
        var writes = new List<byte>();
        var cpu = ExecuteProgram(source, cpu =>
        {
            initialize?.Invoke(cpu);
            cpu.WriteBus = (address, value) =>
            {
                if (address == NESConstants.PPU_ADDR)
                    writes.Add(value);
                cpu.Memory[address] = value;
            };
        });
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        return writes;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NametableWordArrayStoreUsesOperandEncodedIndex(bool runtimeCoordinates)
    {
        // ldc.i4.s and ldloc.s use the integer Write overload.
        var writes = RunPpuWrites($$"""
            byte column = peek(0x6000);
            column &= 31;
            byte a = 0, b = 0, c = 0, d = 0;
            a = b = c = d = 0;
            byte index = 15;
            ushort[] rows = new ushort[17];
            rows[16] = NTADR_A({{(runtimeCoordinates ? "column" : "1")}}, 2);
            rows[index] = NTADR_B({{(runtimeCoordinates ? "column" : "1")}}, 3);
            vram_adr(rows[16]);
            vram_adr(rows[15]);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu => cpu.Memory[0x6000] = 1);
        Assert.Equal(new byte[] { 0x20, 0x41, 0x24, 0x61 }, writes);
    }

    [Fact]
    public void NametableStaticWordArrayStoreWithCoordinateCall()
    {
        var writes = RunPpuWrites("""
            State.rows[1] = NTADR_A(Column(), 2);
            vram_adr(State.rows[1]);
            test_stop();
            while (true) ;
            static byte Column() { byte c = peek(0x6000); c &= 31; return c; }
            static extern void test_stop();
            static class State { public static ushort[] rows = new ushort[2]; }
            """, cpu => cpu.Memory[0x6000] = 1);
        Assert.Equal(new byte[] { 0x20, 0x41 }, writes);
    }

    [Fact]
    public void NametableWordArrayCapturedIndexSurvivesCalleeLocals()
    {
        var writes = RunPpuWrites("""
            State.rows[0] = 0x1234;
            Store();
            vram_adr(State.rows[0]);
            vram_adr(State.rows[1]);
            test_stop();
            while (true) ;
            static void Store()
            {
                byte index = peek(0x6000);
                index &= 1;
                State.rows[index] = NTADR_A(Column(), 2);
            }
            static byte Column() { byte c = peek(0x6001); c &= 31; return c; }
            static extern void test_stop();
            static class State { public static ushort[] rows = new ushort[2]; }
            """, cpu => cpu.Memory[0x6000] = 1);
        Assert.Equal(new byte[] { 0x12, 0x34, 0x20, 0x40 }, writes);
    }

    [Fact]
    public void NametableWordArrayRuntimeIndexAbove127()
    {
        var writes = RunPpuWrites("""
            byte index = peek(0x6000);
            ushort[] rows = new ushort[130];
            rows[1] = 0x1234;
            rows[index] = NTADR_A(1, 2);
            vram_adr(rows[129]);
            vram_adr(rows[1]);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu => cpu.Memory[0x6000] = 129);
        Assert.Equal(new byte[] { 0x20, 0x41, 0x12, 0x34 }, writes);
    }

    [Theory]
    [InlineData(0, 0x43)]
    [InlineData(1, 0x45)]
    public void NametableWordArrayStoreWithConditionalCoordinate(byte flag, byte low)
    {
        var writes = RunPpuWrites("""
            byte index = peek(0x6001);
            index &= 1;
            ushort[] rows = new ushort[2];
            rows[index] = NTADR_A(peek(0x6000) == 0 ? (byte)3 : (byte)5, 2);
            vram_adr(rows[1]);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu => { cpu.Memory[0x6000] = flag; cpu.Memory[0x6001] = 1; });
        Assert.Equal(new byte[] { 0x20, low }, writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NametableWordArrayChainedStaticFieldAssignment(bool runtimeCoordinates)
    {
        var writes = RunPpuWrites($$"""
            byte column = peek(0x6000);
            column &= 31;
            ushort[] rows = new ushort[2];
            rows[1] = State.first = State.second = NTADR_A({{(runtimeCoordinates ? "column" : "1")}}, 2);
            vram_adr(rows[1]);
            vram_adr(State.first);
            vram_adr(State.second);
            test_stop();
            while (true) ;
            static extern void test_stop();
            static class State { public static ushort first, second; }
            """, cpu => cpu.Memory[0x6000] = 1);
        Assert.Equal(new byte[] { 0x20, 0x41, 0x20, 0x41, 0x20, 0x41 }, writes);
    }

    [Fact]
    public void NametableWordArrayStoreWorksOnRepeatedLoopIterations()
    {
        var writes = new List<byte>();
        var cpu = ExecuteProgram("""
            ushort[] rows = new ushort[2];
            byte index = 0;
            while (index < 2)
            {
                rows[index] = NTADR_D(index, 2);
                index++;
            }
            vram_adr(rows[0]);
            vram_adr(rows[1]);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """, cpu => cpu.WriteBus = (address, value) =>
            {
                if (address == NESConstants.PPU_ADDR)
                    writes.Add(value);
                cpu.Memory[address] = value;
            });
        Assert.Equal(new byte[] { 0x2C, 0x40, 0x2C, 0x41 }, writes);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData("8 + index")]
    [InlineData("index + 8")]
    [InlineData("11 - index")]
    [InlineData("offset + index")]
    public void DirectIndexedReadMatchesExplicitFullWidthStorage(string expression)
    {
        string Source(bool explicitIndex) => $$"""
            byte[] data = new byte[32];
            data[8] = 41;
            data[11] = 73;
            byte index = 3, offset = 8;
            byte value = 0;
            byte frame = 0;
            while (frame < 2)
            {
                {{(explicitIndex ? $"int fullIndex = {expression}; value = data[fullIndex];" : $"value = data[{expression}];")}}
                poke(0x6000, value);
                frame++;
            }
            test_stop(); while (true) ;
            static extern void test_stop();
            """;
        var direct = ExecuteProgram(Source(false));
        var explicitStorage = ExecuteProgram(Source(true));
        Assert.Equal(expression == "11 - index" ? 41 : 73, direct.Memory[0x6000]);
        Assert.Equal(explicitStorage.Memory[0x6000], direct.Memory[0x6000]);
        Assert.True(direct.InstructionCount <= explicitStorage.InstructionCount,
            $"Direct: {direct.InstructionCount}; explicit storage: {explicitStorage.InstructionCount}");
        Assert.Equal(Cpu6502.SoftwareStackTop, direct.SoftwareStackPointer);
    }

    [Fact]
    public void DirectIndexedReadStoresThePromotedCarry()
    {
        using var transpiler = BuildProgram(
            """
            byte[] data = new byte[32];
            byte index = 255;
            byte value = data[8 + index];
            poke(0x6000, value);
            test_stop(); while (true) ;
            static extern void test_stop();
            """, out var program);
        const ushort stop = 0x7FF0;
        program.DefineExternalLabel("_test_stop", stop);
        var highStore = Assert.Single(program.GetBlock("main")!.InstructionsWithLabels,
            item => item.Instruction.Opcode == Opcode.STX && item.Instruction.Mode == AddressMode.Absolute);
        ushort highAddress = Assert.IsType<AbsoluteOperand>(highStore.Instruction.Operand).Address;
        var cpu = new Cpu6502(program.ToBytes(), program.BaseAddress, program.GetLabels()["main"]);
        cpu.RunUntil(stop);
        // Observe the generated index storage, not the out-of-bounds array value.
        Assert.Equal(263, cpu.Memory[highAddress - 1] | cpu.Memory[highAddress] << 8);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData("State.Index", 3, false)]
    [InlineData("(byte)(State.Index + 1)", 4, false)]
    [InlineData("(byte)(prefix + State.Index)", 4, false)]
    [InlineData("State.Index", 3, true)]
    [InlineData("(byte)(State.Index + 1)", 4, true)]
    [InlineData("(byte)(prefix + State.Index)", 4, true)]
    public void StaticTargetIndexIsCapturedBeforeValueCall(string index, int target, bool helper)
    {
        string store = $"byte prefix = 1; data[{index}] = State.GetValue();";
        var cpu = ExecuteProgram(
            $$"""
            byte[] data = new byte[8];
            data[3] = 99;
            data[4] = 99;
            data[5] = 99;
            State.Index = 3;
            State.Calls = 0;
            {{(helper ? "Update(data);" : store)}}
            byte first = data[3];
            byte second = data[4];
            byte third = data[5];
            byte after = State.Index;
            byte calls = State.Calls;
            poke(0x6000, first);
            poke(0x6001, second);
            poke(0x6002, third);
            poke(0x6003, after);
            poke(0x6004, calls);
            test_stop();
            while (true) ;
            static extern void test_stop();
            {{(helper ? "static void Update(byte[] data) { " + store + " }" : "")}}
            static class State
            {
                public static byte Index;
                public static byte Calls;
                public static byte GetValue()
                {
                    Index = 5;
                    Calls++;
                    return 91;
                }
            }
            """);
        Assert.Equal(new byte[] { (byte)(target == 3 ? 91 : 99), (byte)(target == 4 ? 91 : 99), 99, 5, 1 },
            cpu.Memory[0x6000..0x6005]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void IndexIsEvaluatedOnceBeforeSideEffectingValue()
    {
        var cpu = ExecuteProgram(
            """
            byte[] data = new byte[8];
            State.Index = 3;
            State.Calls = 0;
            byte frame = 0;
            while (frame < 2)
            {
                data[State.GetIndex()] = State.GetValue();
                frame++;
            }
            byte value = data[3];
            poke(0x6000, value);
            value = data[5];
            poke(0x6001, value);
            value = State.Calls;
            poke(0x6002, value);
            test_stop();
            while (true) ;
            static extern void test_stop();
            static class State
            {
                public static byte Index;
                public static byte Calls;
                public static byte GetIndex()
                {
                    Calls++;
                    return Index;
                }
                public static byte GetValue()
                {
                    Index = 5;
                    Calls++;
                    return 91;
                }
            }
            """);
        Assert.Equal(new byte[] { 91, 91, 4 }, cpu.Memory[0x6000..0x6003]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }

    [Fact]
    public void DifferentArraysAndOffsetsKeepTheirOwnValues()
    {
        var cpu = ExecuteProgram(
            """
            byte[] first = new byte[8];
            byte[] second = new byte[8];
            first[3] = 17;
            first[5] = 99;
            second[3] = 40;
            second[5] = 23;
            State.Value = 7;
            byte index = 3;
            byte frame = 0;
            while (frame < 2)
            {
                first[index] = (byte)(first[index] + second[index + 2]);
                second[index + 2] = State.Value;
                frame++;
            }
            byte value = first[3];
            poke(0x6000, value);
            value = first[5];
            poke(0x6001, value);
            value = second[3];
            poke(0x6002, value);
            value = second[5];
            poke(0x6003, value);
            test_stop();
            while (true) ;
            static extern void test_stop();
            static class State
            {
                public static byte Value;
            }
            """);
        Assert.Equal(new byte[] { 47, 99, 40, 7 }, cpu.Memory[0x6000..0x6004]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Fact]
    public void IndexedReadModifyWrite()
    {
        var cpu = ExecuteProgram(
            """
            byte[] actors = new byte[8];
            actors[0] = 21;
            actors[3] = 75;
            byte index = 0;
            while (index < 1)
            {
                actors[3] = (byte)(actors[3] + 1);
                index++;
            }
            byte value = actors[3];
            poke(0x6000, value);
            value = actors[0];
            poke(0x6001, value);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """);
        Assert.Equal(76, cpu.Memory[0x6000]);
        Assert.Equal(21, cpu.Memory[0x6001]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData("value = data[8 + slot]; value = (byte)(value + 1); data[8 + slot] = value;")]
    [InlineData("data[8 + slot] = (byte)(data[8 + slot] + 1);")]
    [InlineData("data[8 + slot]++;")]
    public void ComputedIndexRepeatedWrites(string update)
    {
        var cpu = ExecuteProgram(
            $$"""
            byte[] data = new byte[32];
            data[8] = 21;
            data[11] = 75;
            byte slot = 3;
            byte value = 0;
            byte frame = 0;
            while (frame < 3)
            {
                {{update}}
                frame++;
            }
            value = data[11];
            poke(0x6000, value);
            value = data[8];
            poke(0x6001, value);
            test_stop();
            while (true) ;
            static extern void test_stop();
            """);
        Assert.Equal(78, cpu.Memory[0x6000]);
        Assert.Equal(21, cpu.Memory[0x6001]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("1 + index")]
    public void StoresNestedHelperReturnValue(string target)
    {
        var cpu = ExecuteProgram(
            $$"""
            byte[] state = new byte[8];
            byte index = 3;
            byte frame = 0;
            while (frame < 2)
            {
                state[{{target}}] = ReadData(index);
                frame++;
            }
            byte value = state[{{target}}];
            poke(0x6000, value);
            test_stop();
            while (true) ;
            static extern void test_stop();
            static byte ReadData(byte index) => Reader.Read(index);
            static class Reader
            {
                public static byte Read(byte index) => (byte)(index + 7);
            }
            """);
        Assert.Equal(10, cpu.Memory[0x6000]);
        Assert.Equal(Cpu6502.SoftwareStackTop, cpu.SoftwareStackPointer);
        Assert.Equal(0xFD, cpu.SP);
    }
}
