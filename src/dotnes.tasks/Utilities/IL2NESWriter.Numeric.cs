using System.Reflection.Metadata;
using dotnes.ObjectModel;
using static dotnes.NESConstants;

namespace dotnes;

partial class IL2NESWriter
{
    MethodNumericTypes? _numericTypes;
    IReadOnlyDictionary<string, MethodNumericTypes>? _numericMethods;
    IReadOnlyDictionary<string, PrimitiveTypeCode?>? _numericFields;
    IReadOnlyDictionary<string, PrimitiveTypeCode?>? _numericClosureFields;
    ILValueAnalysis? _numericValues;
    Dictionary<int, PrimitiveTypeCode> _compactIntLocals = new();
    readonly Dictionary<int, int> _numericArgAdjust = new();
    readonly Dictionary<int, bool> _numericWordAtILOffset = new();
    readonly Dictionary<int, bool> _numericRuntimeAtILOffset = new();

    internal void ConfigureNumericTypes(IReadOnlyDictionary<string, MethodNumericTypes> methods,
        IReadOnlyDictionary<string, PrimitiveTypeCode?>? fields = null,
        IReadOnlyDictionary<string, PrimitiveTypeCode?>? closureFields = null,
        bool allowBooleanArguments = false)
    {
        _numericMethods = methods;
        _numericFields = fields;
        _numericClosureFields = closureFields;
        methods.TryGetValue(MethodName ?? "main", out _numericTypes);
        if (MethodName != null && _numericTypes != null)
        {
            for (int i = 0; i < _numericTypes.Parameters.Length; i++)
                if (_numericTypes.Parameters[i] is not (null or PrimitiveTypeCode.Byte or PrimitiveTypeCode.SByte) &&
                    !(allowBooleanArguments && _numericTypes.Parameters[i] == PrimitiveTypeCode.Boolean))
                    throw new TranspileException(
                        $"Parameter {i} has type {_numericTypes.Parameters[i]}, but user-method scalar arguments " +
                        "currently support byte and sbyte only. Keep word values in locals or use a supported " +
                        "native routine with a documented calling convention.", MethodName);
        }
        if (Instructions != null)
        {
            _numericValues = new ILValueAnalysis(Instructions, _reflectionCache, TryFinallyRegions);
            if (_numericTypes != null)
                _compactIntLocals = new NumericRangeAnalysis(Instructions, _numericTypes, methods, _reflectionCache,
                    fields, closureFields, TryFinallyRegions)
                    .GetCompactIntLocals(MethodName ?? "main");
        }
    }

    /// <summary>How to extend a narrow argument in A into A:X for a 16-bit parameter.</summary>
    internal enum WordArgumentWidening
    {
        /// <summary>The argument already fills A:X, or the parameter is not 16-bit.</summary>
        None,
        /// <summary><c>LDX #$00</c></summary>
        ZeroExtend,
        /// <summary><c>LDX #$00; CMP #$80; BCC +1; DEX</c></summary>
        SignExtend,
    }

    /// <summary>
    /// A narrow last argument only loads A, so a 16-bit parameter would read a stale
    /// X (dotnes#642). Chooses the extension from the declared parameter type and the
    /// argument's type. Call this before the call handler clears the byte-array and
    /// NTADR markers, because the unknown-type fallback reads them.
    /// </summary>
    WordArgumentWidening GetLastWordArgumentWidening(string operand)
    {
        if (Instructions == null || Index < 0 || Index >= Instructions.Length)
            return WordArgumentWidening.None;

        switch (Instructions[Index].CallLastParameterType)
        {
            case PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.Char:
                break;
            // neslib passes uint/int sizes (vram_fill, ...) in A:X; extern methods have no 32-bit ABI.
            case PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.Int32 when !ExternMethodNames.Contains(operand):
                break;
            default:
                return WordArgumentWidening.None;
        }

        var inputs = _numericValues?.Inputs[Index];
        int producer = inputs is { Length: > 0 } ? inputs[inputs.Length - 1] : -1;
        return NumericType(producer) switch
        {
            PrimitiveTypeCode.Byte or PrimitiveTypeCode.Boolean => WordArgumentWidening.ZeroExtend,
            PrimitiveTypeCode.SByte => WordArgumentWidening.SignExtend,
            // Unknown type: keep the #642 heuristic and widen only when X holds no
            // array address, NTADR result, or 16-bit value.
            null when _ldlocByteArrayLabel is null
                && _lastByteArrayLabel is null
                && !_ntadrRuntimeResult
                && !_ushortInAX
                && Stack.Count > 0 && Stack.Peek() is >= 0 and <= byte.MaxValue => WordArgumentWidening.ZeroExtend,
            _ => WordArgumentWidening.None,
        };
    }

    void EmitWordArgumentWidening(WordArgumentWidening widening)
    {
        if (widening == WordArgumentWidening.None)
            return;
        Emit(Opcode.LDX, AddressMode.Immediate, 0x00);
        if (widening == WordArgumentWidening.SignExtend)
        {
            Emit(Opcode.CMP, AddressMode.Immediate, 0x80);
            Emit(Opcode.BCC, AddressMode.Relative, 1);
            Emit(Opcode.DEX, AddressMode.Implied);
        }
    }

    PrimitiveTypeCode? NumericType(int producer)
    {
        if (producer < 0 || Instructions == null || _numericValues == null)
            return null;
        var instruction = Instructions[producer];
        if (instruction.GetLdlocIndex() is int localIndex)
            return _compactIntLocals.TryGetValue(localIndex, out var compact) ? compact
                : _numericTypes != null && localIndex < _numericTypes.Locals.Length
                ? _numericTypes.Locals[localIndex] : null;
        if (NumericArgIndex(instruction) is int argIndex)
            return _numericTypes != null && argIndex < _numericTypes.Parameters.Length
                ? _numericTypes.Parameters[argIndex] : null;
        if (instruction.GetLdcValue() is int constant)
            return constant < sbyte.MinValue ? PrimitiveTypeCode.Int16
                : constant < 0 ? PrimitiveTypeCode.SByte
                : constant <= 255 ? PrimitiveTypeCode.Byte : PrimitiveTypeCode.UInt16;
        return instruction.OpCode switch
        {
            ILOpCode.Ldsfld when instruction.String is string field
                && _numericFields != null && _numericFields.TryGetValue(field, out var fieldType) => fieldType,
            ILOpCode.Ldfld when _structFieldLoads.TryGetValue(producer, out var structField) => structField.Type,
            ILOpCode.Ldfld when instruction.String is string closureField
                && _numericClosureFields != null && _numericClosureFields.TryGetValue(closureField, out var closureType) => closureType,
            ILOpCode.Conv_i1 => PrimitiveTypeCode.SByte,
            ILOpCode.Conv_u1 => PrimitiveTypeCode.Byte,
            ILOpCode.Conv_i2 => PrimitiveTypeCode.Int16,
            ILOpCode.Conv_u2 => PrimitiveTypeCode.UInt16,
            ILOpCode.Call when instruction.String != null
                && _numericMethods != null && _numericMethods.TryGetValue(instruction.String, out var method) => method.ReturnType,
            ILOpCode.Call when instruction.String != null && _reflectionCache.TryReturns16Bit(instruction.String) => PrimitiveTypeCode.UInt16,
            ILOpCode.Call when instruction.String != null && _reflectionCache.HasReturnValue(instruction.String) => PrimitiveTypeCode.Byte,
            ILOpCode.Ldelem_u1 or ILOpCode.Ldind_u1 => PrimitiveTypeCode.Byte,
            ILOpCode.Ldelem_i1 or ILOpCode.Ldind_i1 => PrimitiveTypeCode.SByte,
            ILOpCode.Ldelem_u2 or ILOpCode.Ldind_u2 => PrimitiveTypeCode.UInt16,
            ILOpCode.Ldelem_i2 or ILOpCode.Ldind_i2 => PrimitiveTypeCode.Int16,
            ILOpCode.Neg or ILOpCode.Not when _numericValues.Inputs[producer].Length == 1 =>
                PrimitiveTypeCode.Int16,
            ILOpCode.Div when _numericValues.Inputs[producer].Length == 2 =>
                SignedNumericType(NumericType(_numericValues.Inputs[producer][0]))
                    ? PrimitiveTypeCode.Int16 : PrimitiveTypeCode.UInt16,
            ILOpCode.Rem when _numericValues.Inputs[producer].Length == 2 =>
                NumericType(_numericValues.Inputs[producer][0]),
            ILOpCode.Mul or ILOpCode.Shl when _numericValues.Inputs[producer].Length == 2 =>
                _numericValues.Inputs[producer].Any(input => SignedNumericType(NumericType(input)))
                    ? PrimitiveTypeCode.Int16 : PrimitiveTypeCode.UInt16,
            ILOpCode.And when _numericValues.Inputs[producer].Length == 2
                && _numericValues.Inputs[producer].Any(input => NumericType(input) == PrimitiveTypeCode.Byte) =>
                    PrimitiveTypeCode.Byte,
            ILOpCode.And when _numericValues.Inputs[producer].Length == 2
                && _numericValues.Inputs[producer].Any(input => NumericType(input) == PrimitiveTypeCode.UInt16) =>
                    PrimitiveTypeCode.UInt16,
            ILOpCode.And or ILOpCode.Or or ILOpCode.Xor when _numericValues.Inputs[producer].Length == 2 =>
                _numericValues.Inputs[producer].Any(input => SignedNumericType(NumericType(input)))
                    ? PrimitiveTypeCode.Int16
                    : _numericValues.Inputs[producer].Any(input => WordNumericType(NumericType(input)))
                        ? PrimitiveTypeCode.UInt16 : PrimitiveTypeCode.Byte,
            ILOpCode.Add or ILOpCode.Sub when _numericValues.Inputs[producer].Length == 2
                && _numericValues.Inputs[producer].All(input => NumericType(input) is PrimitiveTypeCode.Byte
                    or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16) =>
                    instruction.OpCode == ILOpCode.Sub
                    || SignedNumericType(NumericType(_numericValues.Inputs[producer][0]))
                    || SignedNumericType(NumericType(_numericValues.Inputs[producer][1]))
                        ? PrimitiveTypeCode.Int16 : PrimitiveTypeCode.UInt16,
            ILOpCode.Shr or ILOpCode.Shr_un when _numericValues.Inputs[producer].Length == 2 =>
                NumericType(_numericValues.Inputs[producer][0]),
            _ => null,
        };
    }

    internal static int? NumericArgIndex(ILInstruction instruction) => instruction.OpCode switch
    {
        ILOpCode.Ldarg_0 => 0,
        ILOpCode.Ldarg_1 => 1,
        ILOpCode.Ldarg_2 => 2,
        ILOpCode.Ldarg_3 => 3,
        ILOpCode.Ldarg_s or ILOpCode.Ldarg => instruction.Integer,
        _ => null,
    };

    static bool SignedNumericType(PrimitiveTypeCode? type) =>
        NumericStorage.IsSigned(type);

    static bool WordNumericType(PrimitiveTypeCode? type) =>
        NumericStorage.IsWord(type);

    bool PureNumericOperand(int producer, out int first)
    {
        first = producer;
        if (producer < 0 || Instructions == null || _numericValues == null)
            return false;
        var instruction = Instructions[producer];
        if (instruction.GetLdcValue() is int constant)
            return constant >= short.MinValue && constant <= ushort.MaxValue;
        if (instruction.GetLdlocIndex() is int localIndex)
            return Locals.TryGetValue(localIndex, out var value)
                && value.Address.HasValue && value.LabelName == null && value.ArraySize == 0;
        if (NumericArgIndex(instruction) is int argIndex)
            return argIndex < ParamIsArray.Length && !ParamIsArray[argIndex]
                && NumericType(producer) is PrimitiveTypeCode.Byte or PrimitiveTypeCode.SByte;
        if (instruction.OpCode == ILOpCode.Ldsfld && instruction.String is string field)
            return StaticFieldAddresses.ContainsKey(field) && !_staticFieldArrayLocals.ContainsKey(field)
                && NumericType(producer) is PrimitiveTypeCode.Byte or PrimitiveTypeCode.SByte
                    or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16;
        if (_structFieldLoads.TryGetValue(producer, out var structField))
        {
            if (structField.Address == null)
                return false;
            first = structField.First;
            return true;
        }
        if (instruction.OpCode == ILOpCode.Ldfld && instruction.String is string closureField)
        {
            if (_numericValues.Inputs[producer].Length == 1
                && _numericValues.Inputs[producer][0] == producer - 1 && producer > 0)
            {
                var receiver = Instructions[producer - 1];
                if (IsClosureMethod && NumericArgIndex(receiver) == ClosureArgIndex
                    || receiver.OpCode is ILOpCode.Ldloca or ILOpCode.Ldloca_s
                        && receiver.Integer == ClosureStructLocalIndex)
                    first = producer - 1;
            }
            return ClosureFieldAddresses.ContainsKey(closureField)
                && NumericType(producer) is PrimitiveTypeCode.Byte or PrimitiveTypeCode.SByte
                    or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16;
        }
        if (instruction.OpCode is ILOpCode.Conv_i1 or ILOpCode.Conv_u1 or ILOpCode.Conv_i2 or ILOpCode.Conv_u2
            && _numericValues.Inputs[producer].Length == 1 && _numericValues.Inputs[producer][0] == producer - 1)
            return PureNumericOperand(_numericValues.Inputs[producer][0], out first);
        return false;
    }

    bool TryNumericOperands(out int left, out int right)
    {
        left = right = -1;
        if (_numericValues == null || Instructions == null || _numericValues.Inputs[Index].Length != 2)
            return false;
        int lhs = _numericValues.Inputs[Index][0], rhs = _numericValues.Inputs[Index][1];
        if (lhs < 0 || rhs < 0)
            return false;
        if (!PureNumericOperand(lhs, out int first)
            || !PureNumericOperand(rhs, out int second)
            || lhs + 1 != second || rhs + 1 != Index)
            return false;
        if (ILBranchTargets.HasEntryAfter(Instructions, first, Index))
            return false;
        for (int i = 0; i < first; i++)
            if (_numericValues.Consumers[i].Any(consumer => consumer >= Index)
                && !IsSavedMemoryAddress(i, Index) && !IsDeferredLeftConstant(i, out _))
                return false;
        for (int i = first; i < Index; i++)
            if (_numericValues.Escapes[i] || _numericValues.Consumers[i].Count > 1)
                return false;
        if (!_blockCountAtILOffset.TryGetValue(Instructions[first].Offset, out int blockStart))
            return false;
        RemoveLastInstructions(GetBufferedBlockCount() - blockStart);
        _argStackAdjust = _numericArgAdjust[Instructions[first].Offset];
        CurrentBlock!.SetNextLabel(InstructionLabel(Instructions[first].Offset));
        _accState = AccumulatorState.Empty;
        _savedState = SavedValueState.None;
        _lastLoadedLocalIndex = null;
        _lastStaticFieldAddress = null;
        left = lhs;
        right = rhs;
        return true;
    }

    void EmitNumericOperand(int producer)
    {
        var instruction = Instructions![producer];
        if (instruction.GetLdcValue() is int constant)
        {
            Emit(Opcode.LDA, AddressMode.Immediate, (byte)constant);
            Emit(Opcode.LDX, AddressMode.Immediate, (byte)(constant >> 8));
        }
        else if (instruction.GetLdlocIndex() is int localIndex)
        {
            var value = Locals[localIndex];
            Emit(Opcode.LDA, AddressMode.Absolute, (ushort)value.Address!.Value);
            if (value.IsWord)
                Emit(Opcode.LDX, AddressMode.Absolute, (ushort)(value.Address.Value + 1));
            else
                EmitNumericExtension(NumericType(producer) == PrimitiveTypeCode.SByte);
        }
        else if (NumericArgIndex(instruction) is int argIndex)
        {
            int offset = _argStackAdjust;
            for (int j = argIndex + 1; j < MethodParamCount; j++)
                offset += ParamIsArray[j] ? 2 : 1;
            Emit(Opcode.LDY, AddressMode.Immediate, checked((byte)offset));
            Emit(Opcode.LDA, AddressMode.IndirectIndexed, sp);
            EmitNumericExtension(NumericType(producer) == PrimitiveTypeCode.SByte);
        }
        else if (instruction.OpCode == ILOpCode.Ldsfld && instruction.String is string field)
        {
            ushort address = StaticFieldAddresses[field];
            Emit(Opcode.LDA, AddressMode.Absolute, address);
            if (WordStaticFields.Contains(field))
                Emit(Opcode.LDX, AddressMode.Absolute, (ushort)(address + 1));
            else
                EmitNumericExtension(NumericType(producer) == PrimitiveTypeCode.SByte);
        }
        else if (_structFieldLoads.TryGetValue(producer, out var structField))
        {
            Emit(Opcode.LDA, AddressMode.Absolute, structField.Address!.Value);
            if (WordNumericType(structField.Type))
                Emit(Opcode.LDX, AddressMode.Absolute, (ushort)(structField.Address.Value + 1));
            else
                EmitNumericExtension(SignedNumericType(structField.Type));
        }
        else if (instruction.OpCode == ILOpCode.Ldfld && instruction.String is string closureField)
        {
            ushort address = ClosureFieldAddresses[closureField];
            Emit(Opcode.LDA, AddressMode.Absolute, address);
            if (WordNumericType(NumericType(producer)))
                Emit(Opcode.LDX, AddressMode.Absolute, (ushort)(address + 1));
            else
                EmitNumericExtension(NumericType(producer) == PrimitiveTypeCode.SByte);
        }
        else
        {
            EmitNumericOperand(_numericValues!.Inputs[producer][0]);
            if (instruction.OpCode is ILOpCode.Conv_i1 or ILOpCode.Conv_u1)
                EmitNumericExtension(instruction.OpCode == ILOpCode.Conv_i1);
        }
    }

    void EmitNumericExtension(bool signed)
    {
        if (signed)
            Emit(Opcode.CMP, AddressMode.Immediate, 0x80);
        Emit(Opcode.LDX, AddressMode.Immediate, 0);
        if (signed)
        {
            Emit(Opcode.BCC, AddressMode.Relative, 1);
            Emit(Opcode.DEX, AddressMode.Implied);
        }
    }

    static bool IsNametableAddressCall(ILInstruction instruction) =>
        instruction is { OpCode: ILOpCode.Call, String: nameof(NES.NESLib.NTADR_A)
            or nameof(NES.NESLib.NTADR_B) or nameof(NES.NESLib.NTADR_C) or nameof(NES.NESLib.NTADR_D) };

    // True when the only use of a value is as the left operand of +, -, >>, &, | or ^.
    bool IsArithmeticLeftOperand(int producer) =>
        _numericValues != null && !_numericValues.Escapes[producer]
        && _numericValues.Consumers[producer] is { Count: 1 } consumers
        && Instructions![consumers[0]].OpCode is ILOpCode.Add or ILOpCode.Sub or ILOpCode.Shr or ILOpCode.Shr_un
            or ILOpCode.And or ILOpCode.Or or ILOpCode.Xor
        && _numericValues.Inputs[consumers[0]][0] == producer;

    // Detect a folded NTADR result still in A:X through straight-line dup/nop.
    // Setting the word flag in the emitter would change the instruction sequence
    // that the string VRAM buffer call expects.
    bool HasFoldedNametableAddressInAX(int producerIndex)
    {
        if (producerIndex < 0 || producerIndex >= Index || _ntadrRuntimeResult || Instructions == null
            || !IsNametableAddressCall(Instructions[producerIndex]))
            return false;

        // A straight-line dup copies the producer on the IL stack without changing A:X.
        for (int i = producerIndex + 1; i <= Index; i++)
        {
            if ((i < Index && Instructions[i].OpCode is not (ILOpCode.Dup or ILOpCode.Nop))
                || (_numericValues != null && _numericValues.Predecessors[i].Any(p => p != i - 1)))
                return false;
        }
        return true;
    }

    // Runtime NTADR saves the low byte in TEMP2 and the high byte in TEMP.
    void EmitLoadNametableAddressIntoAX()
    {
        Emit(Opcode.LDA, AddressMode.ZeroPage, TEMP2);
        Emit(Opcode.LDX, AddressMode.ZeroPage, TEMP);
        _ntadrRuntimeResult = false;
        // Reloading A:X makes both bytes runtime word values for downstream consumers.
        _runtimeValueInA = true;
        _ushortInAX = true;
    }

    // A non-local word assignment can leave its high-byte STX at the tail;
    // keep that store when removing the folded NTADR load for the fallback.
    void RemoveFoldedNametableLoad()
    {
        var block = CurrentBlock!;
        if (block.Count == 0 || block[block.Count - 1] is not { Opcode: Opcode.STX, Mode: AddressMode.Absolute })
            RemoveLastInstructions(2);
    }

    ushort? GetVramAddressStorage()
    {
        if (Instructions == null || _numericValues?.Inputs[Index] is not { Length: 2 or 3 } inputs || inputs[0] < 0)
            return null;

        int producer = inputs[0], data = inputs[1];
        // Only use a store if it runs on every path from the producer to the data argument.
        int assignedStore = -1;
        for (int i = producer + 1; i <= data; i++)
        {
            if (_numericValues.Predecessors[i].Any(p => p != i - 1))
            {
                assignedStore = -1;
                break;
            }
            if (i == data)
                break;
            var instruction = Instructions[i];
            if ((instruction.GetStlocIndex() != null
                    || instruction.OpCode == ILOpCode.Stsfld && IsNametableAddressCall(Instructions[producer]))
                && _numericValues.Inputs[i] is { Length: 1 } store && store[0] == producer)
                assignedStore = i;
            else if (instruction.OpCode is not (ILOpCode.Dup or ILOpCode.Nop))
            {
                assignedStore = -1;
                break;
            }
        }

        if (assignedStore >= 0 && Instructions[assignedStore] is { OpCode: ILOpCode.Stsfld, String: string field }
            && WordStaticFields.Contains(field) && StaticFieldAddresses.TryGetValue(field, out ushort fieldAddress))
            return fieldAddress;

        int? localIndex = assignedStore >= 0 ? Instructions[assignedStore].GetStlocIndex() : null;
        localIndex ??= Instructions[producer].GetLdlocIndex();
        return localIndex.HasValue && Locals.TryGetValue(localIndex.Value, out var address)
            && address.IsWord && address.Address is int location ? (ushort)location : null;
    }

    bool EmitVramAddressFromRuntimeWord(byte flag)
    {
        if (Instructions == null || _numericValues?.Inputs[Index] is not { Length: >= 2 } inputs
            || inputs[0] < 0)
            return false;

        var block = CurrentBlock!;
        if (!TryGetVramAddressLoadAddress(inputs[0], out ushort address))
        {
            // The computed address was in A or A:X before the data argument loaded.
            int data = inputs[1] < 0 ? -1 : Instructions[inputs[1]].Offset;
            if (data < 0 || Instructions[inputs[0]].GetLdcValue().HasValue
                || !_numericRuntimeAtILOffset[data])
                return false;
            bool isWord = _numericWordAtILOffset[data];
            // Removing the data loads must expose the still-live address on every path.
            if (block.Count == _blockCountAtILOffset[data]
                && (isWord || (NumericType(inputs[0]) == PrimitiveTypeCode.Byte
                    && !ILBranchTargets.HasEntryAfter(Instructions, inputs[0], Index))))
            {
                if (!isWord)
                    EmitNumericExtension(signed: false);
                EmitVramAddressFromRegisters(flag);
                return true;
            }
        }
        else if (block.Count >= 2
            && block[block.Count - 2] is { Opcode: Opcode.LDA, Operand: AbsoluteOperand low }
            && block[block.Count - 1] is { Opcode: Opcode.LDX, Operand: AbsoluteOperand high }
            && low.Address == address && high.Address == address + 1)
        {
            EmitVramAddressFromStorage(address, flag);
            return true;
        }
        else if (block.Count >= 4
            && block[block.Count - 4] is { Opcode: Opcode.LDA, Operand: AbsoluteOperand storedLow }
            && block[block.Count - 3] is { Opcode: Opcode.LDX, Operand: AbsoluteOperand storedHigh }
            && storedLow.Address == address && storedHigh.Address == address + 1
            && block[block.Count - 2].Opcode == Opcode.STA
            && block[block.Count - 1].Opcode == Opcode.STX)
        {
            EmitVramAddressFromRegisters(flag);
            return true;
        }

        throw new TranspileException(
            $"The runtime address at IL_{Instructions[Index].Offset:X4} cannot be preserved for a VRAM buffer call. " +
            "Store it in a ushort local before the call.", MethodName);
    }

    void EmitVramAddressFromRegisters(byte flag)
    {
        Emit(Opcode.STA, AddressMode.ZeroPage, TEMP2);
        Emit(Opcode.TXA, AddressMode.Implied);
        if (flag != 0)
            Emit(Opcode.ORA, AddressMode.Immediate, flag);
        Emit(Opcode.STA, AddressMode.ZeroPage, TEMP);
    }

    bool TryGetVramAddressLoadAddress(int producer, out ushort address)
    {
        address = 0;
        if (Instructions == null || _numericValues == null || producer < 0 || producer >= Instructions.Length)
            return false;

        var instruction = Instructions[producer];
        if (instruction.GetLdlocIndex() is int localIndex)
        {
            if (Locals.TryGetValue(localIndex, out var local) && local.IsWord && local.Address is int localAddress)
            {
                address = (ushort)localAddress;
                return true;
            }
            return false;
        }
        if (NumericType(producer) is not (PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.Char))
            return false;
        if (instruction.OpCode == ILOpCode.Ldsfld && instruction.String is string field
            && StaticFieldAddresses.TryGetValue(field, out address))
            return true;
        if (_structFieldLoads.TryGetValue(producer, out var structField))
        {
            // The type check above leaves only word fields.
            address = structField.Address ?? 0;
            return structField.Address != null;
        }
        if (instruction.OpCode == ILOpCode.Ldfld && instruction.String is string closureField
            && ClosureFieldAddresses.TryGetValue(closureField, out address))
            return true;
        return instruction.OpCode is ILOpCode.Conv_u2 or ILOpCode.Conv_i2
            && _numericValues.Inputs[producer] is { Length: 1 } inputs
            && !_numericValues.Predecessors[producer].Any(predecessor => predecessor != producer - 1)
            && TryGetVramAddressLoadAddress(inputs[0], out address);
    }

    void EmitVramAddressFromStorage(ushort address, byte flag)
    {
        var block = CurrentBlock!;
        if (block.Count >= 2
            && block[block.Count - 2] is { Opcode: Opcode.LDA, Operand: AbsoluteOperand lo }
            && lo.Address == address
            && block[block.Count - 1] is { Opcode: Opcode.LDX, Operand: AbsoluteOperand hi }
            && hi.Address == address + 1)
            RemoveLastInstructions(2);
        Emit(Opcode.LDA, AddressMode.Absolute, (ushort)(address + 1));
        if (flag != 0)
            Emit(Opcode.ORA, AddressMode.Immediate, flag);
        Emit(Opcode.STA, AddressMode.ZeroPage, TEMP);
        Emit(Opcode.LDA, AddressMode.Absolute, address);
        Emit(Opcode.STA, AddressMode.ZeroPage, TEMP2);
    }

    void TryNarrowNametableResultToByte(bool wasUshortInAX)
    {
        int producer = _numericValues != null && _numericValues.Inputs[Index].Length == 1
            ? _numericValues.Inputs[Index][0] : -1;
        if (_ntadrRuntimeResult)
        {
            if (_numericValues != null && producer != _ntadrRuntimeProducer)
                return;
            if (Instructions is null || Index == 0 || !IsNametableAddressCall(Instructions[Index - 1]))
                Emit(Opcode.LDA, AddressMode.ZeroPage, TEMP2);
            _ntadrRuntimeResult = false;
            _runtimeValueInA = true;
            _immediateInA = null;
        }
        else if (producer >= 0 && Instructions != null && IsNametableAddressCall(Instructions[producer])
            && (wasUshortInAX || HasFoldedNametableAddressInAX(producer)))
        {
            // Folded (or duplicated-and-stored) NTADR_A/B/C/D already has its low byte in A.
            // Expose it as a runtime byte so downstream arithmetic or calls don't emit an
            // orphaned JSR pusha from LastLDA.
            _runtimeValueInA = true;
            LastLDA = false;
            _immediateInA = null;
        }
    }

    void WriteNumericConversion(ILOpCode code)
    {
        int value = Stack.Count > 0 ? Stack.Pop() : 0;
        switch (code)
        {
            case ILOpCode.Conv_i1:
                Stack.Push(unchecked((sbyte)value));
                bool wasUshortInAX = _ushortInAX;
                _ushortInAX = false;
                TryNarrowNametableResultToByte(wasUshortInAX);
                break;
            case ILOpCode.Conv_u2:
            case ILOpCode.Conv_i2:
                Stack.Push(code == ILOpCode.Conv_i2 ? unchecked((short)value) : unchecked((ushort)value));
                if (!_ushortInAX)
                {
                    int producer = _numericValues != null && _numericValues.Inputs[Index].Length == 1
                        ? _numericValues.Inputs[Index][0] : -1;
                    if (_ntadrRuntimeResult && producer == _ntadrRuntimeProducer)
                    {
                        EmitLoadNametableAddressIntoAX();
                        _verifiedWordResults.Add(Index);
                    }
                    else if (producer >= 0 && Instructions![producer].GetLdcValue() is int constant)
                        Emit(Opcode.LDX, AddressMode.Immediate, (byte)(constant >> 8));
                    else if (!HasFoldedNametableAddressInAX(producer))
                        EmitNumericExtension(SignedNumericType(NumericType(producer)));
                    _ushortInAX = true;
                }
                break;
        }
        _lastStaticFieldAddress = null;
    }

    internal void PrepareNumericReturn(ILInstruction instruction)
    {
        if (instruction.OpCode != ILOpCode.Ret || _numericTypes == null
            || !WordNumericType(_numericTypes.ReturnType))
            return;
        int producer = _numericValues != null && _numericValues.Inputs[Index].Length == 1
            ? _numericValues.Inputs[Index][0] : -1;
        // Runtime NTADR saves the low byte in TEMP2 and the high byte in TEMP.
        if (_ntadrRuntimeResult && producer == _ntadrRuntimeProducer)
            EmitLoadNametableAddressIntoAX();
        // Folded NTADR and other word values already in A:X need no preparation.
        else if (_ushortInAX || HasFoldedNametableAddressInAX(producer))
            return;
        // Constants need their high byte loaded; narrow values need sign or zero extension.
        else if (producer >= 0 && Instructions![producer].GetLdcValue() is int constant)
            Emit(Opcode.LDX, AddressMode.Immediate, (byte)(constant >> 8));
        else
            EmitNumericExtension(SignedNumericType(NumericType(producer)));
        _ushortInAX = true;
    }

    bool TryNumericAddSub(bool isAdd)
    {
        if (_numericValues == null || Instructions == null || _numericValues.Inputs[Index].Length != 2)
            return false;
        int lhs = _numericValues.Inputs[Index][0], rhs = _numericValues.Inputs[Index][1];
        var leftType = NumericType(lhs);
        var rightType = NumericType(rhs);
        NumericStorage.RequireNarrowType(leftType, MethodName);
        NumericStorage.RequireNarrowType(rightType, MethodName);
        bool signed = SignedNumericType(leftType) || SignedNumericType(rightType);
        bool word = WordNumericType(leftType) || WordNumericType(rightType);
        if (lhs < 0 || rhs < 0)
        {
            if (signed || word)
                throw new TranspileException(
                    $"Arithmetic at IL_{Instructions[Index].Offset:X4} has a merged operand whose numeric " +
                    "provenance cannot be represented. Store each conditional result in an explicitly typed " +
                    "byte, sbyte, short or ushort local before the arithmetic.", MethodName);
            return false;
        }
        bool wordResult = RequiresNumericWord(Index, new HashSet<int>());
        if (!signed && isAdd && leftType == PrimitiveTypeCode.Byte
            && Instructions[rhs].GetLdcValue() is > byte.MaxValue)
            return false;
        // Existing word-plus-constant emission is already correct and compact.
        if (!signed && (!wordResult && !word
            || WordNumericType(leftType) && Instructions[rhs].GetLdcValue().HasValue))
            return false;
        bool leftInAX = false;
        if (!TryNumericOperands(out int left, out int right))
        {
            if (UsesStructWordLoad(rhs) || UsesStructWordLoad(lhs) && !Instructions[rhs].GetLdcValue().HasValue)
            {
                if (!TryKeepWordForStructOperand(lhs, rhs))
                    throw new TranspileException(
                        $"Arithmetic at IL_{Instructions[Index].Offset:X4} needs materialized operands. " +
                        "Store each operand in an explicitly typed byte, sbyte, short or ushort local first.", MethodName);
                leftInAX = true;
                left = lhs;
                right = rhs;
            }
            else if (wordResult && _runtimeValueInA && !_ushortInAX
                && Instructions[rhs].GetLdcValue().HasValue)
            {
                EmitNumericExtension(SignedNumericType(leftType));
                _ushortInAX = true;
            }
            if (!leftInAX)
                return false;
        }

        if (!leftInAX && leftType == PrimitiveTypeCode.Byte && rightType == PrimitiveTypeCode.Byte)
        {
            EmitUnsignedByteOperand(Opcode.LDA, left);
            Emit(isAdd ? Opcode.CLC : Opcode.SEC, AddressMode.Implied);
            EmitUnsignedByteOperand(isAdd ? Opcode.ADC : Opcode.SBC, right);
            Emit(Opcode.LDX, AddressMode.Immediate, 0);
            Emit(isAdd ? Opcode.BCC : Opcode.BCS, AddressMode.Relative, 1);
            Emit(isAdd ? Opcode.INX : Opcode.DEX, AddressMode.Implied);
            // Match the generic word path's low-byte N/Z flags without changing A:X.
            Emit(Opcode.ORA, AddressMode.Immediate, 0);
        }
        else
        {
            if (!leftInAX)
                EmitNumericOperand(left);
            Emit(Opcode.STA, AddressMode.ZeroPage, TEMP);
            Emit(Opcode.STX, AddressMode.ZeroPage, TEMP2);
            EmitNumericOperand(right);
            if (isAdd)
            {
                Emit(Opcode.CLC, AddressMode.Implied);
                Emit(Opcode.ADC, AddressMode.ZeroPage, TEMP);
                Emit(Opcode.STA, AddressMode.ZeroPage, TEMP);
                Emit(Opcode.TXA, AddressMode.Implied);
                Emit(Opcode.ADC, AddressMode.ZeroPage, TEMP2);
            }
            else
            {
                Emit(Opcode.STA, AddressMode.ZeroPage, TEMP3);
                Emit(Opcode.LDA, AddressMode.ZeroPage, TEMP);
                Emit(Opcode.SEC, AddressMode.Implied);
                Emit(Opcode.SBC, AddressMode.ZeroPage, TEMP3);
                Emit(Opcode.STA, AddressMode.ZeroPage, TEMP);
                Emit(Opcode.STX, AddressMode.ZeroPage, TEMP3);
                Emit(Opcode.LDA, AddressMode.ZeroPage, TEMP2);
                Emit(Opcode.SBC, AddressMode.ZeroPage, TEMP3);
            }
            Emit(Opcode.TAX, AddressMode.Implied);
            Emit(Opcode.LDA, AddressMode.ZeroPage, TEMP);
        }
        if (Stack.Count > 0) Stack.Pop();
        if (Stack.Count > 0) Stack.Pop();
        Stack.Push(0);
        _accState = AccumulatorState.RuntimeUshort;
        _verifiedWordResults.Add(Index);
        if (leftType is PrimitiveTypeCode.Byte or PrimitiveTypeCode.SByte
            && rightType is PrimitiveTypeCode.Byte or PrimitiveTypeCode.SByte)
            _verifiedPromotedResults.Add(Index);
        return true;
    }

    bool IsStructWordLoad(int producer) =>
        _structFieldLoads.TryGetValue(producer, out var field) && WordNumericType(field.Type);

    /// <summary>
    /// Whether a word field is loaded by the producer or by the arithmetic that computes it.
    /// </summary>
    bool UsesStructWordLoad(int producer) =>
        producer >= 0 && (IsStructWordLoad(producer)
            || Instructions![producer].OpCode is ILOpCode.Add or ILOpCode.Sub or ILOpCode.Conv_u2 or ILOpCode.Conv_i2
                && _numericValues!.Inputs[producer].Any(UsesStructWordLoad));

    /// <summary>
    /// Keeps a computed left operand in A:X by removing the load of the pure right operand that follows it.
    /// </summary>
    bool TryKeepWordForStructOperand(int lhs, int rhs)
    {
        if (!PureNumericOperand(rhs, out int first) || lhs + 1 != first || rhs + 1 != Index
            || ILBranchTargets.HasEntryAfter(Instructions!, lhs, Index)
            || _numericValues!.Escapes[lhs] || _numericValues.Consumers[lhs].Count != 1)
            return false;
        int offset = Instructions![first].Offset;
        if (!_numericRuntimeAtILOffset.TryGetValue(offset, out bool runtime) || !runtime
            || !_numericWordAtILOffset.TryGetValue(offset, out bool word)
            || !word && NumericType(lhs) is not (PrimitiveTypeCode.Byte or PrimitiveTypeCode.SByte)
            || !_blockCountAtILOffset.TryGetValue(offset, out int blockStart))
            return false;
        RemoveLastInstructions(GetBufferedBlockCount() - blockStart);
        _argStackAdjust = _numericArgAdjust[offset];
        CurrentBlock!.SetNextLabel(InstructionLabel(offset));
        if (!word)
            EmitNumericExtension(SignedNumericType(NumericType(lhs)));
        _savedState = SavedValueState.None;
        _lastLoadedLocalIndex = null;
        _lastStaticFieldAddress = null;
        return true;
    }

    void EmitUnsignedByteOperand(Opcode opcode, int producer)
    {
        var instruction = Instructions![producer];
        if (instruction.GetLdcValue() is int constant)
            Emit(opcode, AddressMode.Immediate, (byte)constant);
        else if (instruction.GetLdlocIndex() is int local)
            Emit(opcode, AddressMode.Absolute, checked((ushort)Locals[local].Address!.Value));
        else if (NumericArgIndex(instruction) is int parameter)
        {
            Emit(Opcode.LDY, AddressMode.Immediate, checked((byte)ParameterOffset(parameter)));
            Emit(opcode, AddressMode.IndirectIndexed, sp);
        }
        else if (instruction.OpCode == ILOpCode.Ldsfld && instruction.String is string field)
            Emit(opcode, AddressMode.Absolute, StaticFieldAddresses[field]);
        else if (_structFieldLoads.TryGetValue(producer, out var structField))
            Emit(opcode, AddressMode.Absolute, structField.Address!.Value);
        else if (instruction.OpCode == ILOpCode.Ldfld && instruction.String is string closureField)
            Emit(opcode, AddressMode.Absolute, ClosureFieldAddresses[closureField]);
        else if (instruction.OpCode is ILOpCode.Conv_i1 or ILOpCode.Conv_u1 or ILOpCode.Conv_i2 or ILOpCode.Conv_u2)
            EmitUnsignedByteOperand(opcode, _numericValues!.Inputs[producer][0]);
        else
            throw new TranspileException("Expected a proven pure unsigned-byte operand.", MethodName);
    }

    void WriteLegacyNumericAddSub(bool isAdd)
    {
        bool verified = _ushortInAX && _numericValues != null && Instructions != null
            && _numericValues.Inputs[Index].Length == 2
            && _verifiedWordResults.Contains(_numericValues.Inputs[Index][0])
            && _numericValues.Inputs[Index][1] is >= 0 and int right
            && Instructions[right].GetLdcValue() is >= 0 and <= ushort.MaxValue;
        HandleAddSub(isAdd);
        if (verified && _ushortInAX)
            _verifiedWordResults.Add(Index);
    }

    internal bool TryNumericComparison(ILInstruction instruction)
    {
        var code = instruction.OpCode;
        bool less = code is ILOpCode.Clt or ILOpCode.Clt_un
            or ILOpCode.Blt or ILOpCode.Blt_s or ILOpCode.Blt_un or ILOpCode.Blt_un_s
            or ILOpCode.Ble or ILOpCode.Ble_s or ILOpCode.Ble_un or ILOpCode.Ble_un_s;
        bool greater = code is ILOpCode.Cgt or ILOpCode.Cgt_un
            or ILOpCode.Bgt or ILOpCode.Bgt_s or ILOpCode.Bgt_un or ILOpCode.Bgt_un_s
            or ILOpCode.Bge or ILOpCode.Bge_s or ILOpCode.Bge_un or ILOpCode.Bge_un_s;
        bool equal = code is ILOpCode.Ceq or ILOpCode.Beq or ILOpCode.Beq_s
            or ILOpCode.Ble or ILOpCode.Ble_s or ILOpCode.Ble_un or ILOpCode.Ble_un_s
            or ILOpCode.Bge or ILOpCode.Bge_s or ILOpCode.Bge_un or ILOpCode.Bge_un_s;
        bool unequal = code is ILOpCode.Bne_un or ILOpCode.Bne_un_s;
        bool unsigned = code is ILOpCode.Clt_un or ILOpCode.Cgt_un
            or ILOpCode.Blt_un or ILOpCode.Blt_un_s or ILOpCode.Ble_un or ILOpCode.Ble_un_s
            or ILOpCode.Bgt_un or ILOpCode.Bgt_un_s or ILOpCode.Bge_un or ILOpCode.Bge_un_s;
        if (!(less || greater || equal || unequal) || _numericValues == null
            || _numericValues.Inputs[Index].Length != 2)
            return false;
        int lhs = _numericValues.Inputs[Index][0], rhs = _numericValues.Inputs[Index][1];
        if (lhs < 0 || rhs < 0)
            return false;
        NumericStorage.RequireNarrowType(NumericType(lhs), MethodName);
        NumericStorage.RequireNarrowType(NumericType(rhs), MethodName);
        bool signedLeft = SignedNumericType(NumericType(lhs));
        bool signedRight = SignedNumericType(NumericType(rhs));
        if (!signedLeft && !signedRight
            && !WordNumericType(NumericType(lhs)) && !WordNumericType(NumericType(rhs)))
        {
            if (NumericType(lhs) != PrimitiveTypeCode.Byte || NumericType(rhs) != PrimitiveTypeCode.Byte
                || !HasParameterOperand(lhs) && !HasParameterOperand(rhs)
                || Instructions![rhs].GetLdcValue() != null)
                return false;
            if (TryNumericOperands(out int byteLeft, out int byteRight))
            {
                EmitUnsignedByteOperand(Opcode.LDA, greater ? byteRight : byteLeft);
                EmitUnsignedByteOperand(Opcode.CMP, greater ? byteLeft : byteRight);
            }
            else if (PureNumericOperand(rhs, out int firstRight) && lhs + 1 == firstRight
                && rhs + 1 == Index && !ILBranchTargets.HasEntryAfter(Instructions, lhs, Index)
                && !_numericValues.Escapes[lhs] && _numericValues.Consumers[lhs].Count == 1
                && !_numericValues.Escapes[rhs] && _numericValues.Consumers[rhs].Count == 1
                && _numericRuntimeAtILOffset.TryGetValue(Instructions[firstRight].Offset, out bool runtime) && runtime
                && _blockCountAtILOffset.TryGetValue(Instructions[firstRight].Offset, out int byteStart))
            {
                for (int i = firstRight; i < Index; i++)
                    if (_numericValues.Escapes[i] || _numericValues.Consumers[i].Count > 1)
                        return false;
                // Retain the computed left byte in A; only replace the pure right load.
                RemoveLastInstructions(GetBufferedBlockCount() - byteStart);
                _argStackAdjust = _numericArgAdjust[Instructions[firstRight].Offset];
                CurrentBlock!.SetNextLabel(InstructionLabel(Instructions[firstRight].Offset));
                if (greater)
                {
                    Emit(Opcode.STA, AddressMode.ZeroPage, TEMP);
                    EmitUnsignedByteOperand(Opcode.LDA, rhs);
                    Emit(Opcode.CMP, AddressMode.ZeroPage, TEMP);
                }
                else
                    EmitUnsignedByteOperand(Opcode.CMP, rhs);
                _savedState = SavedValueState.None;
                _lastLoadedLocalIndex = null;
                _lastStaticFieldAddress = null;
            }
            else
                return false;
            string target = ILValueAnalysis.IsBranch(code)
                ? InstructionLabel(ILValueAnalysis.GetBranchTarget(instruction)
                    ?? throw new InvalidOperationException("Numeric branch has no target."))
                : $"{MethodName ?? "main"}_byte_compare_{instruction.Offset:X4}_true";
            if (less || greater)
                EmitWithLabel(Opcode.BCC, AddressMode.Relative, target);
            if (equal || unequal)
                EmitWithLabel(unequal ? Opcode.BNE : Opcode.BEQ, AddressMode.Relative, target);
            Stack.Pop();
            Stack.Pop();
            _ntadrRuntimeResult = false;
            if (ILValueAnalysis.IsBranch(code))
                _accState = AccumulatorState.Empty;
            else
            {
                string byteDone = target + "_done";
                Emit(Opcode.LDA, AddressMode.Immediate, 0);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, byteDone);
                CurrentBlock!.SetNextLabel(target);
                Emit(Opcode.LDA, AddressMode.Immediate, 1);
                CurrentBlock.SetNextLabel(byteDone);
                Emit(Opcode.CMP, AddressMode.Immediate, 0);
                Stack.Push(0);
                _accState = AccumulatorState.Runtime;
            }
            previous = code;
            return true;
        }
        // These branch forms already compare complete A:X against an immediate word.
        // Keep their compact emission; value-producing and mixed-runtime comparisons need this path.
        if (!signedLeft && !signedRight && NumericType(lhs) == PrimitiveTypeCode.UInt16
            && _ushortInAX && Instructions![rhs].GetLdcValue() is >= 0 and <= ushort.MaxValue
            && _numericWordAtILOffset.TryGetValue(Instructions[rhs].Offset, out bool completeWord) && completeWord
            && code is ILOpCode.Blt or ILOpCode.Blt_s or ILOpCode.Blt_un or ILOpCode.Blt_un_s
                or ILOpCode.Bge or ILOpCode.Bge_s or ILOpCode.Bge_un or ILOpCode.Bge_un_s
                or ILOpCode.Beq or ILOpCode.Beq_s or ILOpCode.Bne_un or ILOpCode.Bne_un_s)
            return false;
        bool operandsReloaded = TryNumericOperands(out int left, out int right);
        if (!operandsReloaded)
        {
            if (NumericType(lhs) is PrimitiveTypeCode.Byte or PrimitiveTypeCode.SByte
                    or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16
                && rhs == lhs + 1 && rhs == Index - 1 && Instructions![rhs].GetLdcValue().HasValue
                && !ILBranchTargets.HasEntryAfter(Instructions, lhs, Index)
                && _blockCountAtILOffset.TryGetValue(Instructions[rhs].Offset, out int blockStart))
            {
                // Restore the actual operand before loading the constant, without repeating calls.
                RemoveLastInstructions(GetBufferedBlockCount() - blockStart);
                _argStackAdjust = _numericArgAdjust[Instructions[rhs].Offset];
                CurrentBlock!.SetNextLabel(InstructionLabel(Instructions[rhs].Offset));
                if (!WordNumericType(NumericType(lhs)))
                    EmitNumericExtension(signedLeft);
                else if (!_numericWordAtILOffset[Instructions[rhs].Offset])
                {
                    if (PureNumericOperand(lhs, out _))
                        EmitNumericOperand(lhs);
                    else
                        throw new TranspileException(
                            $"Word comparison at IL_{instruction.Offset:X4} has no complete word operand. " +
                            "Store the value in an explicitly typed short or ushort local before comparing.", MethodName);
                }
                _savedState = SavedValueState.None;
            }
            else
                throw new TranspileException(
                    $"Signed/word comparison at IL_{instruction.Offset:X4} needs materialized operands. " +
                    "Store each operand in an explicitly typed byte, sbyte, short or ushort local before comparing.",
                    MethodName);
            left = lhs;
            right = rhs;
        }

        bool HasParameterOperand(int producer)
        {
            var instruction = Instructions![producer];
            return NumericArgIndex(instruction) != null
                || instruction.OpCode is ILOpCode.Conv_i1 or ILOpCode.Conv_u1 or ILOpCode.Conv_i2 or ILOpCode.Conv_u2
                    && _numericValues!.Inputs[producer].Length == 1
                    && _numericValues.Inputs[producer][0] >= 0
                    && HasParameterOperand(_numericValues.Inputs[producer][0]);
        }

        // CLR promotes both operands to int. A third sign byte keeps unsigned
        // ushort values above 32767 ordered correctly against negative shorts.
        if (operandsReloaded)
            EmitNumericOperand(left);
        Emit(Opcode.STA, AddressMode.ZeroPage, TEMP);
        Emit(Opcode.STX, AddressMode.ZeroPage, TEMP2);
        EmitNumericSign(signedLeft, unsigned);
        Emit(Opcode.STY, AddressMode.ZeroPage, TEMP3);
        EmitNumericOperand(right);
        EmitNumericSign(signedRight, unsigned);

        string prefix = $"{MethodName ?? "main"}_numeric_{instruction.Offset:X4}";
        string yes = prefix + "_true", no = prefix + "_false", done = prefix + "_done";
        string onLess = less || unequal ? yes : no;
        string onGreater = greater || unequal ? yes : no;
        string onEqual = equal ? yes : no;
        Emit(Opcode.CPY, AddressMode.ZeroPage, TEMP3);
        EmitWithLabel(Opcode.BCC, AddressMode.Relative, onGreater);
        EmitWithLabel(Opcode.BNE, AddressMode.Relative, onLess);
        Emit(Opcode.CPX, AddressMode.ZeroPage, TEMP2);
        EmitWithLabel(Opcode.BCC, AddressMode.Relative, onGreater);
        EmitWithLabel(Opcode.BNE, AddressMode.Relative, onLess);
        Emit(Opcode.CMP, AddressMode.ZeroPage, TEMP);
        EmitWithLabel(Opcode.BCC, AddressMode.Relative, onGreater);
        EmitWithLabel(Opcode.BNE, AddressMode.Relative, onLess);
        EmitWithLabel(Opcode.JMP, AddressMode.Absolute, onEqual);
        CurrentBlock!.SetNextLabel(yes);
        Emit(Opcode.LDA, AddressMode.Immediate, 1);
        EmitWithLabel(Opcode.JMP, AddressMode.Absolute, done);
        CurrentBlock.SetNextLabel(no);
        Emit(Opcode.LDA, AddressMode.Immediate, 0);
        CurrentBlock.SetNextLabel(done);
        Emit(Opcode.CMP, AddressMode.Immediate, 0);
        if (Stack.Count > 0) Stack.Pop();
        if (Stack.Count > 0) Stack.Pop();
        if (ILValueAnalysis.IsBranch(code))
        {
            EmitWithLabel(Opcode.BNE, AddressMode.Relative,
                InstructionLabel(ILValueAnalysis.GetBranchTarget(instruction)
                    ?? throw new InvalidOperationException("Numeric branch has no target.")));
            _accState = AccumulatorState.Empty;
        }
        else
        {
            Stack.Push(0);
            _accState = AccumulatorState.Runtime;
        }
        previous = code;
        return true;
    }

    void EmitNumericSign(bool signed, bool unsigned)
    {
        Emit(Opcode.LDY, AddressMode.Immediate, (byte)(unsigned ? 0 : 0x80));
        if (signed)
        {
            Emit(Opcode.CPX, AddressMode.Immediate, 0x80);
            Emit(Opcode.BCC, AddressMode.Relative, 1);
            Emit(Opcode.DEY, AddressMode.Implied);
        }
    }

    internal bool TryNumericShift(ILInstruction instruction)
    {
        if (instruction.OpCode is not (ILOpCode.Shr or ILOpCode.Shr_un) || _numericValues == null
            || _numericValues.Inputs[Index].Length != 2)
            return false;
        int lhs = _numericValues.Inputs[Index][0], rhs = _numericValues.Inputs[Index][1];
        if (!SignedNumericType(NumericType(lhs)))
            return false;
        if (instruction.OpCode == ILOpCode.Shr_un)
            throw new TranspileException(
                $"Signed logical right shift at IL_{instruction.Offset:X4} requires CLR 32-bit promotion, " +
                "which this backend does not implement. Use an arithmetic right shift, or explicitly " +
                "convert to byte/ushort first only if that narrowing is intended.", MethodName);
        if (rhs < 0 || Instructions![rhs].GetLdcValue() is not int count)
            throw new TranspileException(
                $"Signed right shift at IL_{instruction.Offset:X4} requires a constant count. " +
                "Runtime signed shift counts are not supported by the NES numeric backend.", MethodName);
        if (TryNumericOperands(out int left, out _))
            EmitNumericOperand(left);
        else if (_runtimeValueInA)
        {
            if (!_ushortInAX)
                EmitNumericExtension(signed: true);
        }
        else
            throw new TranspileException(
                $"Signed right shift at IL_{instruction.Offset:X4} needs a materialized scalar operand. " +
                "Store the expression in a short or sbyte local before shifting.", MethodName);
        EmitSignedRightShift(Math.Min(count & 31, 16));
        FinishNumericBinary(instruction);
        return true;
    }

    void EmitSignedRightShift(int count)
    {
        for (int i = 0; i < count; i++)
        {
            Emit(Opcode.STX, AddressMode.ZeroPage, TEMP);
            Emit(Opcode.CPX, AddressMode.Immediate, 0x80);
            Emit(Opcode.ROR, AddressMode.ZeroPage, TEMP);
            Emit(Opcode.ROR, AddressMode.Accumulator);
            Emit(Opcode.LDX, AddressMode.ZeroPage, TEMP);
        }
    }

    bool TryNumericDivision(ILInstruction instruction)
    {
        if (instruction.OpCode != ILOpCode.Div || _numericValues == null
            || _numericValues.Inputs[Index].Length != 2)
            return false;
        int lhs = _numericValues.Inputs[Index][0], rhs = _numericValues.Inputs[Index][1];
        if (!SignedNumericType(NumericType(lhs)))
            return false;
        if (rhs < 0 || Instructions![rhs].GetLdcValue() is not int divisor || divisor <= 0
            || divisor > 32768 || (divisor & (divisor - 1)) != 0)
            throw new TranspileException(
                $"Signed division at IL_{instruction.Offset:X4} requires a positive power-of-two constant divisor.", MethodName);
        if (TryNumericOperands(out int left, out _))
            EmitNumericOperand(left);
        else if (lhs == Index - 2 && PureNumericOperand(lhs, out _))
            EmitNumericOperand(lhs);
        else if (_runtimeValueInA)
        {
            if (!_ushortInAX)
                EmitNumericExtension(signed: true);
        }
        else
            throw new TranspileException(
                $"Signed division at IL_{instruction.Offset:X4} needs a materialized scalar operand.", MethodName);
        string shift = $"{MethodName ?? "main"}_divide_{instruction.Offset:X4}";
        Emit(Opcode.CPX, AddressMode.Immediate, 0x80);
        EmitWithLabel(Opcode.BCC, AddressMode.Relative, shift);
        // Bias negative values so arithmetic shifting truncates toward zero.
        Emit(Opcode.CLC, AddressMode.Implied);
        Emit(Opcode.ADC, AddressMode.Immediate, (byte)(divisor - 1));
        Emit(Opcode.STA, AddressMode.ZeroPage, TEMP);
        Emit(Opcode.TXA, AddressMode.Implied);
        Emit(Opcode.ADC, AddressMode.Immediate, (byte)((divisor - 1) >> 8));
        Emit(Opcode.TAX, AddressMode.Implied);
        Emit(Opcode.LDA, AddressMode.ZeroPage, TEMP);
        CurrentBlock!.SetNextLabel(shift);
        int count = 0;
        for (int value = divisor; value > 1; value >>= 1) count++;
        EmitSignedRightShift(count);
        FinishNumericBinary(instruction);
        return true;
    }

}
