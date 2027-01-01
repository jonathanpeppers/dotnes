using System.Reflection.Metadata;
using dotnes.ObjectModel;
using static dotnes.NESConstants;

namespace dotnes;

partial class IL2NESWriter
{
    readonly Dictionary<int, int> _memoryAddressCalls = new();
    readonly Dictionary<int, int> _savedMemoryAddresses = new();
    readonly Stack<(int Producer, int Call)> _memorySaveOrder = new();
    readonly HashSet<int> _runtimeMemoryCalls = new();
    readonly HashSet<int> _memoryBranchTargets = new();
    bool _memoryCallsPrepared;
    // First IL instruction of a runtime NTADR row -> the call, when the column is also runtime.
    Dictionary<int, int>? _nametableRows;

    void EmitConstantPeek(int address)
    {
        // A previous branch/return can leave a tracked runtime value in A, causing
        // WriteLdc to defer the address. Remove only code from this argument, never
        // a preceding return jump or the computation of a live caller value.
        RemoveOperandInstructions(Index - 1, address > byte.MaxValue ? 2 : 1);
        Emit(Opcode.LDA, AddressMode.Absolute, (ushort)address);
        _lastLoadedLocalIndex = null;
        _lastStaticFieldAddress = null;
        _immediateInA = null;
        _pokeLastValue = null;
    }

    void PrepareMemoryOperands()
    {
        if (Instructions is null)
            return;
        if (!_memoryCallsPrepared)
        {
            _memoryCallsPrepared = true;
            if (!Instructions.Any(i => i.OpCode == ILOpCode.Call
                && i.String is nameof(NESLib.peek) or nameof(NESLib.poke)))
                return;
            var analysis = new ILValueAnalysis(Instructions, _reflectionCache, TryFinallyRegions);
            _memoryBranchTargets.UnionWith(Instructions.SelectMany(ILValueAnalysis.GetBranchTargets));
            for (int call = 0; call < Instructions.Length; call++)
            {
                var instruction = Instructions[call];
                if (instruction.OpCode != ILOpCode.Call
                    || instruction.String is not (nameof(NESLib.peek) or nameof(NESLib.poke)))
                    continue;

                int[] inputs = analysis.Inputs[call];
                if (inputs.Length == 0 || inputs.Any(i => i < 0))
                    throw new TranspileException(
                        $"Unable to identify the evaluation-stack operands of {instruction.String} at IL_{instruction.SourceOffset:X4} ({string.Join(", ", inputs)}).",
                        MethodName);
                int address = inputs[0];
                int value = inputs.Length == 2 ? inputs[1] : call;
                bool constantAddress = address == value - 1
                    && Instructions[address].GetLdcValue() != null;
                bool simpleValue = value == call - 1
                    && (Instructions[value].GetLdcValue() != null
                        || Instructions[value].GetLdlocIndex() != null
                        || Instructions[value].OpCode == ILOpCode.Ldsfld);
                if (constantAddress && (value == call || simpleValue))
                    continue;

                _runtimeMemoryCalls.Add(call);
                if (value != call)
                {
                    if (analysis.Escapes[address] || analysis.Consumers[address].Count != 1
                        || Instructions.Skip(address + 1).Take(call - address - 1)
                            .Any(i => ILValueAnalysis.IsBranch(i.OpCode) || i.OpCode == ILOpCode.Ret)
                        || Instructions.Skip(address + 1).Take(call - address)
                            .Any(i => _memoryBranchTargets.Contains(i.Offset)))
                        throw new TranspileException("A dynamic poke address must have one consumer without intervening control flow.", MethodName);
                    _memoryAddressCalls.Add(address, call);
                }
            }
        }

        int producer = Index - 1;
        if (_memoryAddressCalls.TryGetValue(producer, out int memoryCall))
        {
            // The address must survive arbitrary calls while the value is evaluated.
            // The hardware stack does not change cc65 parameter offsets and nests
            // naturally with JSR/RTS and other memory intrinsics.
            NormalizeMemoryAddress(producer);
            Emit(Opcode.PHA, AddressMode.Implied);
            Emit(Opcode.TXA, AddressMode.Implied);
            Emit(Opcode.PHA, AddressMode.Implied);
            _savedMemoryAddresses.Add(producer, memoryCall);
            _memorySaveOrder.Push((producer, memoryCall));
            ForgetSavedOperandInA();
        }
    }

    void ForgetSavedOperandInA()
    {
        _accState = AccumulatorState.Empty;
        _ntadrRuntimeResult = false;
        _lastLoadedLocalIndex = null;
        _lastStaticFieldAddress = null;
        _savedState = SavedValueState.None;
    }

    /// <summary>
    /// Saves a runtime NTADR column as soon as it is in A, before the row overwrites it.
    /// </summary>
    void PrepareNametableColumn()
    {
        if (Instructions is null || _numericValues is null)
            return;
        _nametableRows ??= FindRuntimeNametableRows(Instructions, _numericValues);
        if (_nametableRows.TryGetValue(Index, out int call))
        {
            if (NametableRowKeepsTemp(Index, call))
            {
                Emit(Opcode.STA, AddressMode.ZeroPage, TEMP);
                ForgetSavedOperandInA();
                return;
            }
            int column = _numericValues.Inputs[call][0];
            // An earlier runtime value in A defers loading a constant column.
            if (column >= 0 && Instructions[column].GetLdcValue() is int constant && _immediateInA != constant)
                Emit(Opcode.LDA, AddressMode.Immediate, checked((byte)constant));
            // A computed row can use TEMP. The hardware stack also keeps cc65 parameter offsets unchanged.
            Emit(Opcode.PHA, AddressMode.Implied);
            _memorySaveOrder.Push((column, call));
            if (column >= 0)
                _savedMemoryAddresses.Add(column, call);
        }
        else if (_memorySaveOrder.Count == 0 || !IsNametableAddressCall(Instructions[_memorySaveOrder.Peek().Call]))
            return;

        // While the saved column is the top IL value, A is free. Only dup still reads it, as in x++.
        if (Instructions[Index].OpCode != ILOpCode.Dup
            && StackDepthBefore(Index, _numericValues) == StackDepthBefore(_memorySaveOrder.Peek().Call, _numericValues) - 1)
            ForgetSavedOperandInA();
    }

    /// <summary>
    /// Leaves the column in TEMP and the row in A if <see cref="PrepareNametableColumn"/> saved the column.
    /// </summary>
    bool RestoreNametableColumn()
    {
        if (_nametableRows is null || !_nametableRows.ContainsValue(Index))
            return false;
        if (_memorySaveOrder.Count > 0 && _memorySaveOrder.Peek().Call == Index)
        {
            _savedMemoryAddresses.Remove(_memorySaveOrder.Pop().Producer);
            Emit(Opcode.TAX, AddressMode.Implied);
            Emit(Opcode.PLA, AddressMode.Implied);
            Emit(Opcode.STA, AddressMode.ZeroPage, TEMP);
            Emit(Opcode.TXA, AddressMode.Implied);
        }
        return true;
    }

    // A plain load, or a local array element at a constant index.
    bool NametableRowKeepsTemp(int row, int call) =>
        row == call - 1 && Instructions![row].OpCode != ILOpCode.Call
        || row == call - 3 && Instructions![row].GetLdlocIndex() != null
            && Instructions[row + 1].GetLdcValue() != null && Instructions[row + 2].OpCode == ILOpCode.Ldelem_u1;

    static int StackDepthBefore(int index, ILValueAnalysis values) =>
        values.Predecessors[index].Count == 0 ? 0 : values.Outputs[values.Predecessors[index][0]].Length;

    static Dictionary<int, int> FindRuntimeNametableRows(ILInstruction[] instructions, ILValueAnalysis values)
    {
        var rows = new Dictionary<int, int>();
        for (int call = 0; call < instructions.Length; call++)
        {
            if (!IsNametableAddressCall(instructions[call]) || values.Inputs[call] is not { Length: 2 } inputs)
                continue;
            int colEnd = LastConsumerBefore(values, inputs[0], call);
            int rowEnd = LastConsumerBefore(values, inputs[1], call);
            bool plainConstantCol = IsConstant(inputs[0]) && colEnd == inputs[0];
            bool plainConstantRow = IsConstant(inputs[1]) && rowEnd == inputs[1];
            if (plainConstantRow && colEnd == inputs[0])
                continue;
            int row = colEnd >= 0 ? colEnd + 1 : FindMergedColumnEnd(call, values);
            if (plainConstantCol && !CombinesRuntimeValues(row, call) && rowEnd == inputs[1])
                continue;
            if (!plainConstantCol && MultiplySavesColumn(colEnd, call))
                continue;
            if (row >= 0)
                rows.Add(row, call);
        }
        return rows;

        bool IsConstant(int producer) => producer >= 0 && instructions[producer].GetLdcValue() != null;

        static int LastConsumerBefore(ILValueAnalysis values, int producer, int limit)
        {
            if (producer < 0)
                return producer;
            int last = producer;
            var pending = new Stack<int>();
            var visited = new HashSet<int> { producer };
            pending.Push(producer);
            while (pending.Count > 0)
            {
                int current = pending.Pop();
                foreach (int consumer in values.Consumers[current])
                {
                    if (consumer >= limit || !visited.Add(consumer))
                        continue;
                    if (consumer > last)
                        last = consumer;
                    pending.Push(consumer);
                }
            }
            return last;
        }

        // The general paths keep a constant column safe unless an operator has a runtime right operand.
        bool CombinesRuntimeValues(int row, int call)
        {
            for (int i = row; i < call; i++)
                if (IsByteBinary(instructions[i].OpCode) && !IsConstant(values.Inputs[i][1]))
                    return true;
            return false;
        }

        // For (byte)(a + x * b), (byte)(c + local * d), the multiply handler saves the column itself.
        bool MultiplySavesColumn(int column, int call) =>
            column >= 0 && call == column + 7
            && instructions[column].OpCode == ILOpCode.Conv_u1
            && instructions[column - 1].OpCode == ILOpCode.Add
            && instructions[column + 1].GetLdcValue() != null
            && instructions[column + 2].GetLdlocIndex() != null
            && instructions[column + 3].GetLdcValue() != null
            && instructions[column + 4].OpCode == ILOpCode.Mul
            && instructions[column + 5].OpCode == ILOpCode.Add;
    }

    // A conditional column has no single producer. Its row starts where the branches merge.
    static int FindMergedColumnEnd(int call, ILValueAnalysis values)
    {
        int slot = StackDepthBefore(call, values) - 2;
        for (int i = call - 1; slot >= 0 && i > 0; i--)
            if (values.Predecessors[i].Any(p => slot < values.Outputs[p].Length && values.Outputs[p][slot] >= 0))
                return i;
        return -1;
    }

    /// <summary>
    /// Computes an operator whose left operand is not in A, TEMP or on the cc65 stack, where the general
    /// paths expect it: an earlier value was saved, or the left operand is a constant that was not loaded.
    /// </summary>
    bool TryWriteDeferredByteBinary(ILOpCode op)
    {
        if (_numericValues is null || !IsByteBinary(op)
            || _numericValues.Inputs[Index] is not { Length: 2 } inputs)
            return false;

        if ((_memorySaveOrder.Count > 0 || HasDeferredLeftConstantOnStack(inputs[0]))
            && inputs.All(input => NumericType(input) == PrimitiveTypeCode.Byte)
            && Instructions![inputs[1]].GetLdcValue() == null
            && TryNumericOperands(out int left, out int right))
        {
            EmitUnsignedByteOperand(Opcode.LDA, left);
            if (op is ILOpCode.Add or ILOpCode.Sub)
                Emit(op == ILOpCode.Add ? Opcode.CLC : Opcode.SEC, AddressMode.Implied);
            EmitUnsignedByteOperand(op == ILOpCode.Sub ? Opcode.SBC : CommutativeOpcode(op), right);
        }
        else if (IsDeferredLeftConstant(inputs[0], out byte constant))
            EmitDeferredLeftConstant(op, constant);
        else
            return false;

        Stack.Pop();
        Stack.Pop();
        Stack.Push(0);
        _runtimeValueInA = true;
        previous = op;
        return true;
    }

    bool HasDeferredLeftConstantOnStack(int first)
    {
        if (_numericValues is null || first <= 0)
            return false;
        for (int i = 0; i < first; i++)
            if (_numericValues.Consumers[i].Any(consumer => consumer >= Index)
                && IsDeferredLeftConstant(i, out _))
                return true;
        return false;
    }

    // The right operand is a byte in A or a word in A:X.
    void EmitDeferredLeftConstant(ILOpCode op, byte constant)
    {
        if (!_ushortInAX && RequiresNumericWord(Index, new HashSet<int>()))
        {
            Emit(Opcode.LDX, AddressMode.Immediate, 0);
            _ushortInAX = true;
        }
        if (op == ILOpCode.Sub)
        {
            // constant - value == constant + ~value + 1
            if (_ushortInAX)
            {
                Emit(Opcode.PHA, AddressMode.Implied);
                Emit(Opcode.TXA, AddressMode.Implied);
                Emit(Opcode.EOR, AddressMode.Immediate, 0xFF);
                Emit(Opcode.TAX, AddressMode.Implied);
                Emit(Opcode.PLA, AddressMode.Implied);
            }
            Emit(Opcode.EOR, AddressMode.Immediate, 0xFF);
        }
        if (op is ILOpCode.Add or ILOpCode.Sub)
            Emit(op == ILOpCode.Add ? Opcode.CLC : Opcode.SEC, AddressMode.Implied);
        Emit(CommutativeOpcode(op), AddressMode.Immediate, constant);
        if (_ushortInAX && op is (ILOpCode.Add or ILOpCode.Sub))
        {
            Emit(Opcode.BCC, AddressMode.Relative, 1);
            Emit(Opcode.INX, AddressMode.Implied);
        }
        else if (_ushortInAX && op == ILOpCode.And)
            Emit(Opcode.LDX, AddressMode.Immediate, 0);
        _immediateInA = null;
        _lastLoadedLocalIndex = null;
        _lastStaticFieldAddress = null;
    }

    static Opcode CommutativeOpcode(ILOpCode op) => op switch
    {
        ILOpCode.And => Opcode.AND,
        ILOpCode.Or => Opcode.ORA,
        ILOpCode.Xor => Opcode.EOR,
        _ => Opcode.ADC,
    };

    static bool IsByteBinary(ILOpCode op) =>
        op is ILOpCode.Add or ILOpCode.Sub or ILOpCode.And or ILOpCode.Or or ILOpCode.Xor;

    /// <summary>
    /// A byte constant left of a runtime value is not loaded while an earlier operand is saved, before a
    /// parameter load, or when the right operand is a bitwise or compound expression whose evaluation would
    /// otherwise push the constant to the cc65 stack and leave it unbalanced.
    /// <see cref="TryWriteDeferredByteBinary"/> applies it to the right operand in A.
    /// </summary>
    bool IsDeferredLeftConstant(int producer, out byte constant)
    {
        constant = 0;
        if (_numericValues is null || producer < 0
            || Instructions![producer].GetLdcValue() is not (>= 0 and <= byte.MaxValue and int value)
            || _numericValues.Consumers[producer] is not { Count: 1 } consumers)
            return false;
        int consumer = consumers[0];
        var op = Instructions[consumer].OpCode;
        if (!IsByteBinary(op) || _numericValues.Inputs[consumer][0] != producer)
            return false;
        int right = _numericValues.Inputs[consumer][1];
        if (right < 0 || Instructions[right].GetLdcValue() != null)
            return false;
        if (NumericType(right) == PrimitiveTypeCode.SByte && RequiresNumericWord(consumer, new HashSet<int>()))
            return false;
        if (_memorySaveOrder.Count == 0)
        {
            bool isBitwise = op is ILOpCode.And or ILOpCode.Or or ILOpCode.Xor;
            bool nametableArg = NumericArgIndex(Instructions[producer + 1]) != null && FeedsNametableCall(producer);
            bool rhsHasByteBinary = false;
            for (int i = producer + 1; i < consumer; i++)
            {
                if (IsByteBinary(Instructions[i].OpCode))
                {
                    rhsHasByteBinary = true;
                    break;
                }
            }
            if (!isBitwise && !nametableArg && !rhsHasByteBinary)
                return false;
        }
        constant = (byte)value;
        return true;
    }

    bool FeedsNametableCall(int producer)
    {
        while (_numericValues!.Consumers[producer] is { Count: 1 } consumers)
        {
            producer = consumers[0];
            if (IsNametableAddressCall(Instructions![producer]))
                return true;
        }
        return false;
    }

    bool IsSavedMemoryAddress(int producer, int consumer) =>
        _savedMemoryAddresses.TryGetValue(producer, out int memoryCall)
        && producer < consumer && consumer < memoryCall;

    void NormalizeMemoryAddress(int producer)
    {
        // NTADR's dedicated handler emits A:X but intentionally bypasses normal
        // return tracking. Its declared word result must not be zero-extended.
        bool wordResult = Instructions is not null
            && Instructions[producer].OpCode == ILOpCode.Call
            && Instructions[producer].String is string method
            && _reflectionCache.TryReturns16Bit(method);
        if (!_ushortInAX && !wordResult)
            Emit(Opcode.LDX, AddressMode.Immediate, (byte)0);
    }

    void EmitRuntimePeek()
    {
        Stack.Pop();
        NormalizeMemoryAddress(Index - 1);
        Emit(Opcode.STA, AddressMode.ZeroPage, ptr1);
        Emit(Opcode.STX, AddressMode.ZeroPage, (byte)(ptr1 + 1));
        Emit(Opcode.LDY, AddressMode.Immediate, (byte)0);
        Emit(Opcode.LDA, AddressMode.IndirectIndexed, ptr1);
        _lastLoadedLocalIndex = null;
        _lastStaticFieldAddress = null;
        _immediateInA = null;
        _pokeLastValue = null;
    }

    void EmitRuntimePoke()
    {
        if (_memorySaveOrder.Count == 0 || _memorySaveOrder.Peek().Call != Index)
            throw new TranspileException("The dynamic poke address does not match the most recently saved operand.", MethodName);
        var saved = _memorySaveOrder.Pop();
        _savedMemoryAddresses.Remove(saved.Producer);
        Stack.Pop();
        Stack.Pop();
        Emit(Opcode.TAX, AddressMode.Implied);
        Emit(Opcode.PLA, AddressMode.Implied);
        Emit(Opcode.STA, AddressMode.ZeroPage, (byte)(ptr1 + 1));
        Emit(Opcode.PLA, AddressMode.Implied);
        Emit(Opcode.STA, AddressMode.ZeroPage, ptr1);
        Emit(Opcode.TXA, AddressMode.Implied);
        Emit(Opcode.LDY, AddressMode.Immediate, (byte)0);
        Emit(Opcode.STA, AddressMode.IndirectIndexed, ptr1);
        _lastLoadedLocalIndex = null;
        _lastStaticFieldAddress = null;
        _immediateInA = null;
        _pokeLastValue = null;
    }
}
