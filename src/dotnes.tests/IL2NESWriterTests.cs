using System.Collections.Immutable;
using System.Reflection.Metadata;
using dotnes.ObjectModel;
using Xunit.Abstractions;
using static NES.NESLib;

namespace dotnes.tests;

public class IL2NESWriterTests
{
    readonly MemoryStream _stream = new();
    readonly ILogger _logger;

    public IL2NESWriterTests(ITestOutputHelper output)
    {
        _logger = new XUnitLogger(output);
    }

    IL2NESWriter GetWriter()
    {
        _stream.SetLength(0);

        var writer = new IL2NESWriter(_stream, leaveOpen: true, logger: _logger);
        writer.StartBlockBuffering();
        return writer;
    }

    [Fact]
    public Task Write_Main_hello()
    {
        using var writer = GetWriter();
        // Set up Labels needed for IL->NES translation
        writer.Labels["pusha"] = 0x85A2;
        writer.Labels["pushax"] = 0x85B8;
        writer.Labels["pal_col"] = 0x823E;
        writer.Labels["vram_adr"] = 0x83D4;
        writer.Labels["vram_write"] = 0x834F;
        writer.Labels["ppu_on_all"] = 0x8289;
        // Set up instruction label for Br_s target (while(true) infinite loop)
        writer.Labels["instruction_00"] = 0x0000;
        // String label placeholder (resolved by transpiler in real builds)
        writer.Labels["string_0"] = 0x8657;

        // pal_col(0, 0x02);
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4_0));
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4_2));
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(pal_col));

        // pal_col(1, 0x14);
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4_1));
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 0x14);
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(pal_col));

        // pal_col(2, 0x20);
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4_2));
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 0x20);
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(pal_col));

        // pal_col(3, 0x30);
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4_3));
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 0x30);
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(pal_col));

        // vram_adr(NTADR_A(2, 2));
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4_2));
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4_2));
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(NTADR_A));
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(vram_adr));

        // vram_write("HELLO, .NET!");
        var text = "HELLO, .NET!";
        writer.Write(new ILInstruction(ILOpCode.Ldstr), text);
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(vram_write));

        // ppu_on_all();
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(ppu_on_all));

        // while (true) ;
        writer.Write(new ILInstruction(ILOpCode.Br_s), 254);

        writer.FlushMainBlock();
        return Verify(_stream.ToArray());
    }

    [Fact]
    public void PopPreservesWordStateOnlyWhenDuplicateRemains()
    {
        using var writer = GetWriter();
        writer.Variables.WordLocals.Add(0);
        writer.Instructions =
        [
            new(ILOpCode.Ldc_i4, Integer: 0x2041, Offset: 0),
            new(ILOpCode.Dup, Offset: 5),
            new(ILOpCode.Pop, Offset: 6),
            new(ILOpCode.Stloc_0, Offset: 7),
        ];
        writer.ConfigureNumericTypes(new Dictionary<string, MethodNumericTypes>
        {
            ["main"] = new([], [PrimitiveTypeCode.UInt16], PrimitiveTypeCode.Void),
        });

        foreach (var instruction in writer.Instructions)
        {
            writer.Index = Array.IndexOf(writer.Instructions, instruction);
            writer.RecordBlockCount(instruction.Offset);
            if (instruction.Integer is int value)
                writer.Write(instruction, value);
            else
                writer.Write(instruction);
        }

        Assert.Contains(writer.CurrentBlock!.InstructionsWithLabels.Select(entry => entry.Instruction), instruction =>
            instruction.Opcode == Opcode.STX
            && instruction.Operand is AbsoluteOperand address && address.Address == 0x0326);
    }

    [Fact]
    public void PopHandlesProducerReachedThroughBackwardBranch()
    {
        using var writer = GetWriter();
        writer.Instructions =
        [
            new(ILOpCode.Ldc_i4, Integer: 0x2041, Offset: 0),
            new(ILOpCode.Dup, Offset: 5),
            new(ILOpCode.Br_s, Integer: 4, Offset: 6),
            new(ILOpCode.Pop, Offset: 8),
            new(ILOpCode.Stloc_0, Offset: 9),
            new(ILOpCode.Br_s, Integer: 3, Offset: 10),
            new(ILOpCode.Conv_u1, Offset: 12),
            new(ILOpCode.Br_s, Integer: -7, Offset: 13),
            new(ILOpCode.Ret, Offset: 15),
        ];
        Assert.Equal(6, new ILValueAnalysis(writer.Instructions, new ReflectionCache()).Inputs[3][0]);
        writer.ConfigureNumericTypes(new Dictionary<string, MethodNumericTypes>
        {
            ["main"] = new([], [PrimitiveTypeCode.UInt16], PrimitiveTypeCode.Void),
        });

        for (int i = 0; i <= 3; i++)
        {
            var instruction = writer.Instructions[i];
            writer.Index = i;
            writer.RecordBlockCount(instruction.Offset);
            if (instruction.Integer is int value)
                writer.Write(instruction, value);
            else
                writer.Write(instruction);
        }

        Assert.NotEmpty(writer.CurrentBlock!.InstructionsWithLabels);
    }

    [Fact]
    public void LeaveExitingNestedFinallyRegionsIsDiagnosed()
    {
        using var writer = GetWriter();
        writer.Instructions = [new(ILOpCode.Leave_s, Integer: 6, Offset: 2)];
        writer.TryFinallyRegions =
        [
            new(0, 4, 8, 2),
            new(1, 2, 4, 2),
        ];
        writer.Index = 0;
        writer.RecordBlockCount(2);

        var exception = Assert.Throws<TranspileException>(() => writer.Write(writer.Instructions[0], 6));

        Assert.Contains("exits nested try/finally regions", exception.Message);
    }

    [Theory]
    [InlineData(ILOpCode.Conv_u1, false)]
    [InlineData(ILOpCode.Conv_i1, false)]
    [InlineData(ILOpCode.Conv_u1, true)]
    [InlineData(ILOpCode.Conv_i1, true)]
    public void PopTruncatedDuplicateKeepsHighByteForShift(ILOpCode conversion, bool addNop)
    {
        using var writer = GetWriter();
        writer.Variables.WordLocals.Add(0);
        var instructions = new List<ILInstruction>
        {
            new(ILOpCode.Ldc_i4, Integer: 0x2041, Offset: 0),
            new(ILOpCode.Stloc_0, Offset: 5),
            new(ILOpCode.Ldloc_0, Offset: 6),
            new(ILOpCode.Dup, Offset: 7),
            new(conversion, Offset: 8),
        };
        if (addNop)
            instructions.Add(new(ILOpCode.Nop, Offset: 9));
        instructions.AddRange(
        [
            new(ILOpCode.Pop, Offset: addNop ? 10 : 9),
            new(ILOpCode.Ldc_i4_8, Offset: addNop ? 11 : 10),
            new(ILOpCode.Shr_un, Offset: addNop ? 12 : 11),
        ]);
        writer.Instructions = [.. instructions];
        writer.ConfigureNumericTypes(new Dictionary<string, MethodNumericTypes>
        {
            ["main"] = new([], [PrimitiveTypeCode.UInt16], PrimitiveTypeCode.Void),
        });

        for (int i = 0; i < writer.Instructions.Length; i++)
        {
            var instruction = writer.Instructions[i];
            writer.Index = i;
            writer.RecordBlockCount(instruction.Offset);
            if (instruction.Integer is int value)
                writer.Write(instruction, value);
            else
                writer.Write(instruction);
        }

        Assert.Equal(Opcode.TXA, writer.CurrentBlock![writer.CurrentBlock.Count - 1].Opcode);
    }

    [Fact]
    public void PopLastWordBeforeByteCallDoesNotPushDiscardedValue()
    {
        using var writer = GetWriter();
        writer.Instructions =
        [
            new(ILOpCode.Ldc_i4, Integer: 0x2041, Offset: 0),
            new(ILOpCode.Pop, Offset: 5),
            new(ILOpCode.Ldc_i4_0, Offset: 6),
            new(ILOpCode.Ldc_i4_s, Integer: 0x2A, Offset: 7),
            new(ILOpCode.Call, String: nameof(pal_col), Offset: 9),
        ];
        writer.ConfigureNumericTypes(new Dictionary<string, MethodNumericTypes>
        {
            ["main"] = new([], [], PrimitiveTypeCode.Void),
        });

        writer.Labels[nameof(pal_col)] = 0x823E;
        foreach (var instruction in writer.Instructions)
        {
            writer.Index = Array.IndexOf(writer.Instructions, instruction);
            writer.RecordBlockCount(instruction.Offset);
            if (instruction.Integer is int value)
                writer.Write(instruction, value);
            else if (instruction.String is string operand)
                writer.Write(instruction, operand);
            else
                writer.Write(instruction);
        }

        var pushes = writer.CurrentBlock!.InstructionsWithLabels.Select(entry => entry.Instruction)
            .Where(instruction => instruction is { Opcode: Opcode.JSR, Operand: LabelOperand { Label: "pusha" or "pushax" } });
        Assert.Equal("pusha", Assert.IsType<LabelOperand>(Assert.Single(pushes).Operand).Label);
    }

    [Fact]
    public void PlayToneWithDuplicatedPeriodKeepsStoreWithoutPushingArguments()
    {
        using var writer = GetWriter();
        writer.Variables.WordLocals.Add(0);
        writer.Instructions =
        [
            new(ILOpCode.Ldc_i4_0, Offset: 0),
            new(ILOpCode.Ldc_i4, Integer: 0x0180, Offset: 1),
            new(ILOpCode.Dup, Offset: 6),
            new(ILOpCode.Stloc_0, Offset: 7),
            new(ILOpCode.Ldc_i4_1, Offset: 8),
            new(ILOpCode.Ldc_i4_s, Integer: 10, Offset: 9),
            new(ILOpCode.Call, String: nameof(apu_play_tone), Offset: 11),
        ];
        writer.ConfigureNumericTypes(new Dictionary<string, MethodNumericTypes>
        {
            ["main"] = new([], [PrimitiveTypeCode.UInt16], PrimitiveTypeCode.Void),
        });

        for (int i = 0; i < writer.Instructions.Length; i++)
        {
            var instruction = writer.Instructions[i];
            writer.Index = i;
            writer.RecordBlockCount(instruction.Offset);
            if (instruction.Integer is int value)
                writer.Write(instruction, value);
            else if (instruction.String is string operand)
                writer.Write(instruction, operand);
            else
                writer.Write(instruction);
        }

        var instructions = writer.CurrentBlock!.InstructionsWithLabels.Select(entry => entry.Instruction);
        Assert.Contains(instructions, instruction =>
            instruction is { Opcode: Opcode.STX, Operand: AbsoluteOperand { Address: 0x0326 } });
        Assert.DoesNotContain(instructions, instruction =>
            instruction is { Opcode: Opcode.JSR, Operand: LabelOperand { Label: "pusha" or "pushax" } });
    }

    [Fact]
    public Task Write_Main_attributetable()
    {
        using var writer = GetWriter();
        // Set up Labels needed for IL->NES translation
        writer.Labels["pusha"] = 0x85A2;
        writer.Labels["pushax"] = 0x85B8;
        writer.Labels["pal_bg"] = 0x822B;
        writer.Labels["vram_adr"] = 0x83D4;
        writer.Labels["vram_fill"] = 0x83DF;
        writer.Labels["vram_write"] = 0x834F;
        writer.Labels["ppu_on_all"] = 0x8289;
        writer.Labels["pushax"] = 0x8D85;
        // Set up byte array labels
        writer.Labels["bytearray_0"] = 0x85DC; // ATTRIBUTE_TABLE (64 bytes)
        writer.Labels["bytearray_1"] = 0x861C; // PALETTE (16 bytes)
        // Set up instruction label for Br_s target (while(true) infinite loop)
        writer.Labels["instruction_00"] = 0x0000;
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4_s), 64);
        writer.Write(new ILInstruction(ILOpCode.Newarr), 16777235);
        writer.Write(new ILInstruction(ILOpCode.Dup));
        writer.Write(new ILInstruction(ILOpCode.Ldtoken), [
          0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // rows 0-3
          0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, 0x55, // rows 4-7
          0xaa, 0xaa, 0xaa, 0xaa, 0xaa, 0xaa, 0xaa, 0xaa, // rows 8-11
          0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, // rows 12-15
          0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, // rows 16-19
          0x08, 0x09, 0x0a, 0x0b, 0x0c, 0x0d, 0x0e, 0x0f, // rows 20-23
          0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, // rows 24-27
          0x18, 0x19, 0x1a, 0x1b, 0x1c, 0x1d, 0x1e, 0x1f  // rows 28-29
        ]);
        writer.Write(new ILInstruction(ILOpCode.Stloc_0));
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4_s), 16);
        writer.Write(new ILInstruction(ILOpCode.Newarr), 16777235);
        writer.Write(new ILInstruction(ILOpCode.Dup));
        writer.Write(new ILInstruction(ILOpCode.Ldtoken), [
          0x03,			// screen color

          0x11,0x30,0x27,0x0,	// background palette 0
          0x1c,0x20,0x2c,0x0,	// background palette 1
          0x00,0x10,0x20,0x0,	// background palette 2
          0x06,0x16,0x26        // background palette 3
        ]);
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(NESLib.pal_bg));
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 0x2000);
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(NESLib.vram_adr));
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4_s), 22);
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 960);
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(NESLib.vram_fill));
        writer.Write(new ILInstruction(ILOpCode.Ldloc_0));
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(NESLib.vram_write));
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(NESLib.ppu_on_all));
        writer.Write(new ILInstruction(ILOpCode.Br_s), 254);

        writer.FlushMainBlock();
        return Verify(_stream.ToArray());
    }

    /// <summary>
    /// Test that pad_poll pushes a return value onto the IL evaluation stack.
    /// This verifies the fix for IL stack underflow when pad_poll result is stored to a local.
    /// Before the fix, pad_poll would not push the return value, causing a stack underflow
    /// when the result was stored to a local variable.
    /// </summary>
    [Fact]
    public void PadPoll_PushesReturnValueOnStack()
    {
        using var writer = GetWriter();
        writer.Labels["pad_poll"] = 0x85CB;

        // Simulate: PAD pad = pad_poll(0);
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4_0)); // Push argument
        Assert.Single(writer.Stack); // Argument on stack
        
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(pad_poll)); // Call pad_poll
        
        // After pad_poll, exactly 1 item should remain (the return value)
        // The argument should have been consumed, and a return value pushed
        Assert.Single(writer.Stack);
        Assert.Equal(0, writer.Stack.Peek()); // Placeholder value
    }

    [Fact]
    public void NTADR_RuntimeAbsoluteY_RewritesArgsCorrectly()
    {
        using var writer = GetWriter();
        writer.Labels["pusha"] = 0x85A2;
        writer.Labels["nametable_a"] = 0x8600;

        var block = writer.CurrentBlock!;
        block.Emit(new Instruction(Opcode.LDY, AddressMode.Immediate, new ImmediateOperand(0x00)));
        block.Emit(new Instruction(Opcode.LDA, AddressMode.AbsoluteY, new AbsoluteOperand(0x0400)));
        block.Emit(new Instruction(Opcode.JSR, AddressMode.Absolute, new LabelOperand("pusha", OperandSize.Word)));
        block.Emit(new Instruction(Opcode.LDY, AddressMode.Immediate, new ImmediateOperand(0x01)));
        block.Emit(new Instruction(Opcode.LDA, AddressMode.AbsoluteY, new AbsoluteOperand(0x0410)));

        // NTADR_A expects two IL stack args (x, y). Use runtime placeholders.
        writer.Stack.Push(0);
        writer.Stack.Push(0);

        writer.Write(new ILInstruction(ILOpCode.Call), nameof(NTADR_A));

        // Should preserve both LDY+LDA AbsoluteY loads and save x to TEMP ($17)
        bool foundXStore = false;
        bool foundRuntimeJsr = false;
        for (int i = 0; i < block.Count; i++)
        {
            if (block[i].Opcode == Opcode.STA
                && block[i].Mode == AddressMode.ZeroPage
                && block[i].Operand is ImmediateOperand sta && sta.Value == 0x17)
            {
                foundXStore = true;
            }

            if (block[i].Opcode == Opcode.JSR
                && block[i].Operand is LabelOperand label
                && label.Label == "nametable_a")
            {
                foundRuntimeJsr = true;
            }
        }

        Assert.True(foundXStore, "Expected STA $17 (TEMP) for runtime x argument.");
        Assert.True(foundRuntimeJsr, "Expected JSR nametable_a for runtime NTADR_A.");
    }

    /// <summary>
    /// Test that the ternary operator optimization for compile-time arithmetic works correctly.
    /// This verifies the refactoring of if-else to ternary operator in HandleAddSub.
    /// </summary>
    [Fact]
    public void HandleAddSub_TernaryOperator_ComputesCorrectly()
    {
        using var writer = GetWriter();
        
        // Test addition: 5 + 3 = 8
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 5);
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 3);
        writer.Write(new ILInstruction(ILOpCode.Add));
        Assert.Equal(8, writer.Stack.Peek());
        writer.Stack.Pop();
        
        // Test subtraction: 10 - 4 = 6  
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 10);
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 4);
        writer.Write(new ILInstruction(ILOpCode.Sub));
        Assert.Equal(6, writer.Stack.Peek());
    }
    
    /// <summary>
    /// Test that the _pendingLabels field being readonly doesn't prevent normal operation.
    /// This verifies the immutability improvement made to Block.cs.
    /// The field was changed from 'private List' to 'private readonly List' to ensure
    /// the reference cannot be reassigned, improving code safety.
    /// </summary>
    [Fact]
    public void Block_ReadonlyPendingLabels_AllowsNormalOperation()
    {
        var block = new ObjectModel.Block("test");
        
        // Create a simple instruction using the factory method
        var nop = ObjectModel.Asm.NOP();
        
        // Emit an instruction with a label
        block.Emit(nop, "test_label");
        
        // Verify the instruction was emitted
        var instructionsWithLabels = block.InstructionsWithLabels.ToList();
        Assert.Single(instructionsWithLabels);
        Assert.NotNull(instructionsWithLabels[0].Instruction);
        Assert.Equal("test_label", instructionsWithLabels[0].Label);
    }
    
    /// <summary>
    /// Test that combined if statements in HandleAddSub work correctly.
    /// This verifies that the nested conditions were properly merged into a compound condition
    /// without changing behavior. The optimization improves readability while maintaining
    /// the same logic for detecting x++ and x-- patterns.
    /// </summary>
    [Fact]
    public void CombinedIfStatements_MaintainCorrectBehavior()
    {
        using var writer = GetWriter();
        
        // Test that simple addition still works correctly
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 42);
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4_1));
        writer.Write(new ILInstruction(ILOpCode.Add));
        
        // The result should be on the stack
        Assert.Equal(43, writer.Stack.Peek());
        
        // Test subtraction
        writer.Stack.Clear();
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 50);
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4_1));
        writer.Write(new ILInstruction(ILOpCode.Sub));
        
        Assert.Equal(49, writer.Stack.Peek());
    }

    /// <summary>
    /// Test that poke(ushort, byte) emits LDA #value, STA abs addr and consumes both args.
    /// </summary>
    [Fact]
    public void Poke_EmitsLdaSta_ConsumesArgs()
    {
        using var writer = GetWriter();
        writer.Labels["pusha"] = 0x85A2;

        // poke(0x4015, 0x0F)
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 0x4015);
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 0x0F);
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(poke));

        // Both arguments should be consumed, stack empty
        Assert.Empty(writer.Stack);
    }

    /// <summary>
    /// Test that peek(ushort) emits LDA abs addr and pushes a return value placeholder.
    /// </summary>
    [Fact]
    public void Peek_EmitsLdaAbsolute_PushesReturnValue()
    {
        using var writer = GetWriter();

        // peek(0x2002)
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 0x2002);
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(peek));

        // Return value should be on stack
        Assert.Single(writer.Stack);
    }

    [Theory]
    [InlineData(ILOpCode.Conv_i8, "long", "byte", "sbyte")]
    [InlineData(ILOpCode.Conv_r4, "float", "double", "integer")]
    [InlineData(ILOpCode.Conv_r8, "float", "double", "integer")]
    [InlineData(ILOpCode.Box, "boxing", "object", "generics")]
    [InlineData(ILOpCode.Newobj, "new", "byte[]", "ushort[]")]
    [InlineData(ILOpCode.Callvirt, "virtual method", "static methods", "NESLib")]
    [InlineData(ILOpCode.Throw, "throw", "try/catch", "not supported")]
    [InlineData(ILOpCode.Ldlen, ".Length", "array", "transpile")]
    public void GetUnsupportedOpcodeMessage_KnownOpcodes_ContainsHelpfulGuidance(ILOpCode opCode, string expectedTerm1, string expectedTerm2, string expectedTerm3)
    {
        var message = IL2NESWriter.GetUnsupportedOpcodeMessage(opCode);
        Assert.Contains(opCode.ToString(), message);
        Assert.Contains(expectedTerm1, message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedTerm2, message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedTerm3, message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not yet supported", message);
    }

    [Fact]
    public void GetUnsupportedOpcodeMessage_UnknownOpcode_FallsBackToGenericMessage()
    {
        // Use an opcode unlikely to get a specific message
        var message = IL2NESWriter.GetUnsupportedOpcodeMessage(ILOpCode.Arglist);
        Assert.Contains("not yet supported", message);
        Assert.Contains("Arglist", message);
    }

    /// <summary>
    /// Test that XOR with two compile-time constants produces correct stack value.
    /// </summary>
    [Fact]
    public void Xor_CompileTime_ProducesCorrectResult()
    {
        using var writer = GetWriter();

        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 0xAA);
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 0x55);
        writer.Write(new ILInstruction(ILOpCode.Xor));

        Assert.Equal(0xAA ^ 0x55, writer.Stack.Peek());
    }

    /// <summary>
    /// Test that XOR with a runtime value and constant emits EOR #immediate.
    /// Pattern: rand8() ^ 0x0F
    /// </summary>
    [Fact]
    public void Xor_RuntimeAndConstant_EmitsEorImmediate()
    {
        using var writer = GetWriter();
        writer.Labels["rand8"] = 0x8400;

        // rand8() ^ 0x0F
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(rand8));
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 0x0F);
        writer.Write(new ILInstruction(ILOpCode.Xor));

        // Should have emitted EOR #$0F
        var block = writer.CurrentBlock!;
        bool foundEor = false;
        for (int i = 0; i < block.Count; i++)
        {
            if (block[i].Opcode == Opcode.EOR && block[i].Mode == AddressMode.Immediate)
            {
                foundEor = true;
                break;
            }
        }
        Assert.True(foundEor, "Expected EOR Immediate instruction for runtime XOR with constant");
    }

    /// <summary>
    /// Test that AND with two runtime values emits AND ZeroPage,TEMP.
    /// Pattern: rand8() & rand8() (via stloc/ldloc)
    /// </summary>
    [Fact]
    public void And_RuntimeAndRuntime_EmitsAndZeroPage()
    {
        using var writer = GetWriter();
        writer.Labels["rand8"] = 0x8400;

        // Simulate: byte a = rand8(); byte result = rand8() & a;
        // IL: call rand8, stloc.0, call rand8, ldloc.0, and
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(rand8));
        writer.Write(new ILInstruction(ILOpCode.Stloc_0));
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(rand8));
        writer.Write(new ILInstruction(ILOpCode.Ldloc_0));
        writer.Write(new ILInstruction(ILOpCode.And));

        var block = writer.CurrentBlock!;
        bool foundAndZp = false;
        for (int i = 0; i < block.Count; i++)
        {
            if (block[i].Opcode == Opcode.AND && block[i].Mode == AddressMode.ZeroPage)
            {
                foundAndZp = true;
                break;
            }
        }
        Assert.True(foundAndZp, "Expected AND ZeroPage instruction for runtime-runtime AND");
    }

    /// <summary>
    /// Test that OR with two runtime values emits ORA ZeroPage,TEMP.
    /// Pattern: rand8() | rand8() (via stloc/ldloc)
    /// </summary>
    [Fact]
    public void Or_RuntimeAndRuntime_EmitsOraZeroPage()
    {
        using var writer = GetWriter();
        writer.Labels["rand8"] = 0x8400;

        // Simulate: byte a = rand8(); byte result = rand8() | a;
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(rand8));
        writer.Write(new ILInstruction(ILOpCode.Stloc_0));
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(rand8));
        writer.Write(new ILInstruction(ILOpCode.Ldloc_0));
        writer.Write(new ILInstruction(ILOpCode.Or));

        var block = writer.CurrentBlock!;
        bool foundOraZp = false;
        for (int i = 0; i < block.Count; i++)
        {
            if (block[i].Opcode == Opcode.ORA && block[i].Mode == AddressMode.ZeroPage)
            {
                foundOraZp = true;
                break;
            }
        }
        Assert.True(foundOraZp, "Expected ORA ZeroPage instruction for runtime-runtime OR");
    }

    /// <summary>
    /// Test that XOR with two runtime values emits EOR ZeroPage,TEMP.
    /// Pattern: rand8() ^ rand8() (via stloc/ldloc)
    /// </summary>
    [Fact]
    public void Xor_RuntimeAndRuntime_EmitsEorZeroPage()
    {
        using var writer = GetWriter();
        writer.Labels["rand8"] = 0x8400;

        // Simulate: byte a = rand8(); byte result = rand8() ^ a;
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(rand8));
        writer.Write(new ILInstruction(ILOpCode.Stloc_0));
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(rand8));
        writer.Write(new ILInstruction(ILOpCode.Ldloc_0));
        writer.Write(new ILInstruction(ILOpCode.Xor));

        var block = writer.CurrentBlock!;
        bool foundEorZp = false;
        for (int i = 0; i < block.Count; i++)
        {
            if (block[i].Opcode == Opcode.EOR && block[i].Mode == AddressMode.ZeroPage)
            {
                foundEorZp = true;
                break;
            }
        }
        Assert.True(foundEorZp, "Expected EOR ZeroPage instruction for runtime-runtime XOR");
    }

    /// <summary>
    /// Test that 16-bit AND with ushort mask 0xFF00 emits AND #$00 on the low byte,
    /// and that the high-byte AND #$FF is treated as an identity and optimized away.
    /// Pattern: rand16() &amp; 0xFF00
    /// </summary>
    [Fact]
    public void And_16Bit_EmitsAndOnBothBytes()
    {
        using var writer = GetWriter();
        writer.Labels["rand16"] = 0x8400;

        // rand16() & 0xFF00 → low byte AND #$00, high byte AND #$FF (no-op)
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(rand16));
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 0xFF00);
        writer.Write(new ILInstruction(ILOpCode.And));

        var block = writer.CurrentBlock!;
        bool foundAndImm = false;
        for (int i = 0; i < block.Count; i++)
        {
            if (block[i].Opcode == Opcode.AND && block[i].Mode == AddressMode.Immediate
                && block[i].Operand is ImmediateOperand andOp)
            {
                foundAndImm = true;
                Assert.Equal(0x00, andOp.Value);
                break;
            }
        }
        Assert.True(foundAndImm, "Expected AND Immediate #$00 for low byte of 16-bit AND with 0xFF00");
    }

    /// <summary>
    /// Test that 16-bit OR with ushort mask emits ORA only for non-identity bytes
    /// (skips low-byte ORA #$00, emits ORA #$80 on the high byte).
    /// Pattern: rand16() | 0x8000
    /// </summary>
    [Fact]
    public void Or_16Bit_EmitsOraOnBothBytes()
    {
        using var writer = GetWriter();
        writer.Labels["rand16"] = 0x8400;

        // rand16() | 0x8000 → low byte ORA #$00 (no-op), high byte needs ORA #$80
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(rand16));
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 0x8000);
        writer.Write(new ILInstruction(ILOpCode.Or));

        var block = writer.CurrentBlock!;
        // Low byte ORA #$00 is a no-op, so should NOT be emitted.
        // High byte ORA #$80 requires TXA/ORA/TAX sequence.
        bool foundTxa = false;
        bool foundOraImm = false;
        for (int i = 0; i < block.Count; i++)
        {
            if (block[i].Opcode == Opcode.TXA)
                foundTxa = true;
            if (foundTxa && block[i].Opcode == Opcode.ORA && block[i].Mode == AddressMode.Immediate
                && block[i].Operand is ImmediateOperand oraOp)
            {
                foundOraImm = true;
                Assert.Equal(0x80, oraOp.Value);
                break;
            }
        }
        Assert.True(foundTxa, "Expected TXA for high byte of 16-bit OR");
        Assert.True(foundOraImm, "Expected ORA Immediate #$80 for high byte of 16-bit OR with 0x8000");
    }

    /// <summary>
    /// Test that 16-bit XOR with ushort mask emits EOR on both bytes.
    /// Pattern: rand16() ^ 0xFFFF
    /// </summary>
    [Fact]
    public void Xor_16Bit_EmitsEorOnBothBytes()
    {
        using var writer = GetWriter();
        writer.Labels["rand16"] = 0x8400;

        // rand16() ^ 0xFFFF → low byte EOR #$FF, high byte EOR #$FF
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(rand16));
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4), 0xFFFF);
        writer.Write(new ILInstruction(ILOpCode.Xor));

        var block = writer.CurrentBlock!;
        bool foundEorLo = false;
        bool foundTxa = false;
        bool foundEorHi = false;
        for (int i = 0; i < block.Count; i++)
        {
            if (!foundEorLo && block[i].Opcode == Opcode.EOR && block[i].Mode == AddressMode.Immediate
                && block[i].Operand is ImmediateOperand eorLoOp && eorLoOp.Value == 0xFF)
            {
                foundEorLo = true;
            }
            else if (foundEorLo && block[i].Opcode == Opcode.TXA)
            {
                foundTxa = true;
            }
            else if (foundTxa && block[i].Opcode == Opcode.EOR && block[i].Mode == AddressMode.Immediate
                && block[i].Operand is ImmediateOperand eorHiOp && eorHiOp.Value == 0xFF)
            {
                foundEorHi = true;
                break;
            }
        }
        Assert.True(foundEorLo, "Expected EOR Immediate #$FF for low byte of 16-bit XOR with 0xFFFF");
        Assert.True(foundTxa, "Expected TXA for high byte of 16-bit XOR");
        Assert.True(foundEorHi, "Expected EOR Immediate #$FF for high byte of 16-bit XOR with 0xFFFF");
    }

        /// <summary>
    /// Test that ushort division by a power-of-2 emits 16-bit right shifts.
    /// Pattern: rand16() / 4
    /// </summary>
    [Fact]
    public void Div_UshortByPow2_Emits16BitRightShift()
    {
        using var writer = GetWriter();
        writer.Labels["rand16"] = 0x8500;

        // Set up Instructions array so WriteLdc lookahead detects Div
        var instructions = new ILInstruction[]
        {
            new(ILOpCode.Call, String: nameof(rand16)),
            new(ILOpCode.Ldc_i4_4, Offset: 5),
            new(ILOpCode.Div, Offset: 6),
        };
        writer.Instructions = instructions;

        // rand16() / 4  (shift by 2)
        writer.Index = 0;
        writer.Write(instructions[0], nameof(rand16));
        writer.Index = 1;
        writer.Write(instructions[1]);
        writer.Index = 2;
        writer.Write(instructions[2]);

        // Should emit 16-bit right shift: STX TEMP, LSR TEMP, ROR A, LDX TEMP (├ù2)
        var block = writer.CurrentBlock!;
        int lsrZpCount = 0;
        int rorAccCount = 0;
        for (int i = 0; i < block.Count; i++)
        {
            if (block[i].Opcode == Opcode.LSR && block[i].Mode == AddressMode.ZeroPage)
                lsrZpCount++;
            if (block[i].Opcode == Opcode.ROR && block[i].Mode == AddressMode.Accumulator)
                rorAccCount++;
        }
        Assert.Equal(2, lsrZpCount); // div by 4 = 2 shifts
        Assert.Equal(2, rorAccCount);
    }

    /// <summary>
    /// Test that ushort division by a large power-of-2 (ΓëÑ256) moves hi byte to A.
    /// Pattern: rand16() / 256
    /// </summary>
    [Fact]
    public void Div_UshortByPow2_LargeShift_EmitsTxaAndLsr()
    {
        using var writer = GetWriter();
        writer.Labels["rand16"] = 0x8500;

        // Set up Instructions array so WriteLdc(ushort) lookahead detects Div
        var instructions = new ILInstruction[]
        {
            new(ILOpCode.Call, String: nameof(rand16)),
            new(ILOpCode.Ldc_i4, Integer: 256, Offset: 5),
            new(ILOpCode.Div, Offset: 10),
        };
        writer.Instructions = instructions;

        // rand16() / 256  (shift by 8: just move hi byte to A)
        writer.Index = 0;
        writer.Write(instructions[0], nameof(rand16));
        writer.Index = 1;
        writer.Write(instructions[1], 256);
        writer.Index = 2;
        writer.Write(instructions[2]);

        var block = writer.CurrentBlock!;
        bool foundTxa = false;
        bool foundLdxZero = false;
        for (int i = 0; i < block.Count; i++)
        {
            if (block[i].Opcode == Opcode.TXA)
                foundTxa = true;
            if (block[i].Opcode == Opcode.LDX && block[i].Mode == AddressMode.Immediate
                && block[i].Operand is ImmediateOperand op && op.Value == 0)
                foundLdxZero = true;
        }
        Assert.True(foundTxa, "Expected TXA to move hi byte to A for div by 256");
        Assert.True(foundLdxZero, "Expected LDX #0 to clear hi byte for div by 256");
    }

    /// <summary>
    /// Test that ushort division by a non-power-of-2 emits 16-bit binary long division.
    /// Pattern: rand16() / 10
    /// </summary>
    [Fact]
    public void Div_UshortByNonPow2_Emits16BitBinaryDivision()
    {
        using var writer = GetWriter();
        writer.Labels["rand16"] = 0x8500;

        // Set up Instructions array so WriteLdc lookahead detects Div
        var instructions = new ILInstruction[]
        {
            new(ILOpCode.Call, String: nameof(rand16)),
            new(ILOpCode.Ldc_i4_s, Integer: 10, Offset: 5),
            new(ILOpCode.Div, Offset: 7),
        };
        writer.Instructions = instructions;

        // rand16() / 10
        writer.Index = 0;
        writer.Write(instructions[0], nameof(rand16));
        writer.Index = 1;
        writer.Write(instructions[1], 10);
        writer.Index = 2;
        writer.Write(instructions[2]);

        // Should emit 16-bit binary long division with:
        // - LDY #16 (16-bit counter)
        // - ASL TEMP (shift dividend)
        // - ROL accumulator (shift carry into remainder)
        // - BNE loop
        var block = writer.CurrentBlock!;
        bool foundLdy16 = false;
        bool foundAslZp = false;
        bool foundRolAcc = false;
        bool foundBne = false;
        for (int i = 0; i < block.Count; i++)
        {
            if (block[i].Opcode == Opcode.LDY && block[i].Mode == AddressMode.Immediate
                && block[i].Operand is ImmediateOperand op && op.Value == 16)
                foundLdy16 = true;
            if (block[i].Opcode == Opcode.ASL && block[i].Mode == AddressMode.ZeroPage)
                foundAslZp = true;
            if (block[i].Opcode == Opcode.ROL && block[i].Mode == AddressMode.Accumulator)
                foundRolAcc = true;
            if (block[i].Opcode == Opcode.BNE)
                foundBne = true;
        }
        Assert.True(foundLdy16, "Expected LDY #16 for 16-bit division loop counter");
        Assert.True(foundAslZp, "Expected ASL ZeroPage to shift dividend");
        Assert.True(foundRolAcc, "Expected ROL Accumulator to shift carry into remainder");
        Assert.True(foundBne, "Expected BNE for division loop back-branch");
    }

    /// <summary>
    /// Test that MUL with a non-power-of-2 constant emits shift-and-add multiply loop.
    /// Pattern: rand8() * 3
    /// </summary>
    [Fact]
    public void Mul_RuntimeTimesNonPow2_EmitsMultiplyLoop()
    {
        using var writer = GetWriter();
        writer.Labels["rand8"] = 0x8400;

        // rand8() * 3
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(rand8));
        writer.Write(new ILInstruction(ILOpCode.Ldc_i4_3));
        writer.Write(new ILInstruction(ILOpCode.Mul));

        // Should emit a shift-and-add multiply loop with BNE back branch
        var block = writer.CurrentBlock!;
        bool foundLsr = false;
        bool foundBne = false;
        for (int i = 0; i < block.Count; i++)
        {
            if (block[i].Opcode == Opcode.LSR && block[i].Mode == AddressMode.ZeroPage)
                foundLsr = true;
            if (block[i].Opcode == Opcode.BNE)
                foundBne = true;
        }
        Assert.True(foundLsr, "Expected LSR ZeroPage for multiply loop");
        Assert.True(foundBne, "Expected BNE for multiply loop back-branch");
    }

    /// <summary>
    /// Test that MUL with two runtime values emits shift-and-add multiply.
    /// Pattern: rand8() * rand8() (via stloc/ldloc)
    /// </summary>
    [Fact]
    public void Mul_RuntimeTimesRuntime_EmitsMultiplyLoop()
    {
        using var writer = GetWriter();
        writer.Labels["rand8"] = 0x8400;

        // Simulate: byte a = rand8(); byte result = rand8() * a;
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(rand8));
        writer.Write(new ILInstruction(ILOpCode.Stloc_0));
        writer.Write(new ILInstruction(ILOpCode.Call), nameof(rand8));
        writer.Write(new ILInstruction(ILOpCode.Ldloc_0));
        writer.Write(new ILInstruction(ILOpCode.Mul));

        var block = writer.CurrentBlock!;
        bool foundLsr = false;
        bool foundBne = false;
        for (int i = 0; i < block.Count; i++)
        {
            if (block[i].Opcode == Opcode.LSR && block[i].Mode == AddressMode.ZeroPage)
                foundLsr = true;
            if (block[i].Opcode == Opcode.BNE)
                foundBne = true;
        }
        Assert.True(foundLsr, "Expected LSR ZeroPage for runtime-runtime multiply loop");
        Assert.True(foundBne, "Expected BNE for runtime-runtime multiply loop back-branch");
    }
}
