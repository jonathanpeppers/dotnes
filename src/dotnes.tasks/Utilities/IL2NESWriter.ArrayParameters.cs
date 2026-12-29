using System.Reflection.Metadata;
using dotnes.ObjectModel;
using static dotnes.NESConstants;
using Local = dotnes.LocalVariableManager.Local;

namespace dotnes;

partial class IL2NESWriter
{
    internal Dictionary<string, Local> StaticArrayAliases { get; init; } = new(StringComparer.Ordinal);
    internal IReadOnlyDictionary<int, Local> FixedArrayAllocations { get; init; } = new Dictionary<int, Local>();
    internal ISet<int> ProvenStaticArrayStores { get; init; } = new HashSet<int>();

    bool ArrayIndexNeedsPreservation(int index) =>
        Instructions is not null && ArrayOperandLowering.IndexNeedsPreservation(Instructions, index);

    internal Dictionary<string, bool[]> UserMethodArrayParameters { get; init; } = new(StringComparer.Ordinal);
    internal ISet<string> UnsupportedArrayHelperSignatures { get; init; } = new HashSet<string>();
    readonly Dictionary<int, int> _arrayArgumentAdjustments = new();

    int ParameterOffset(int parameter)
    {
        int offset = _argStackAdjust;
        for (int i = parameter + 1; i < MethodParamCount; i++)
            offset += i < ParamIsArray.Length && ParamIsArray[i] ? 2 : 1;
        return offset;
    }

    void EmitArrayParameterPointer(Local array)
    {
        if (array.ArrayParameterIndex is not int parameter)
            throw new TranspileException("Expected a byte-array parameter.", MethodName);

        Emit(Opcode.LDY, AddressMode.Immediate, checked((byte)ParameterOffset(parameter)));
        Emit(Opcode.LDA, AddressMode.IndirectIndexed, sp);
        Emit(Opcode.STA, AddressMode.ZeroPage, ptr1);
        Emit(Opcode.INY, AddressMode.Implied);
        Emit(Opcode.LDA, AddressMode.IndirectIndexed, sp);
        Emit(Opcode.STA, AddressMode.ZeroPage, ptr1 + 1);
    }

    void EmitArrayParameterRead(Local array)
    {
        // The index is in X. Resolve the pointer at the access, not before an RHS
        // or a nested call that can reuse zero-page scratch.
        EmitArrayParameterPointer(array);
        Emit(Opcode.TXA, AddressMode.Implied);
        Emit(Opcode.TAY, AddressMode.Implied);
        Emit(Opcode.LDA, AddressMode.IndirectIndexed, ptr1);
    }

    void EmitArrayParameterWrite(Local array)
    {
        // Keep the computed value in A and the index in X across pointer setup.
        Emit(Opcode.PHA, AddressMode.Implied);
        EmitArrayParameterPointer(array);
        Emit(Opcode.TXA, AddressMode.Implied);
        Emit(Opcode.TAY, AddressMode.Implied);
        Emit(Opcode.PLA, AddressMode.Implied);
        Emit(Opcode.STA, AddressMode.IndirectIndexed, ptr1);
    }

    void RemoveArrayArgumentLoads(int offset, bool preservePriorOperand = false)
    {
        if (!_blockCountAtILOffset.TryGetValue(offset, out int blockCount))
            throw new TranspileException("Array operands have no recorded instruction boundary.", MethodName);
        var preservedSave = SavedValueState.None;
        int preservedStackAdjust = 0;
        if (preservePriorOperand && CurrentBlock is { } block && blockCount < block.Count)
        {
            var first = block[blockCount];
            if (first.Opcode == Opcode.STA && first.Mode == AddressMode.ZeroPage
                && first.Operand is ImmediateOperand imm && imm.Value == (byte)TEMP)
            {
                blockCount++;
                preservedSave = SavedValueState.ToTemp;
            }
            else if (first.Opcode == Opcode.JSR && first.Operand is LabelOperand label
                && label.Label is "pusha" or "pushax")
            {
                blockCount++;
                preservedSave = SavedValueState.ViaPusha;
                preservedStackAdjust = label.Label == "pushax" ? 2 : 1;
            }
        }
        RemoveLastInstructions(GetBufferedBlockCount() - blockCount);
        if (_arrayArgumentAdjustments.TryGetValue(offset, out int adjustment))
            _argStackAdjust = adjustment + preservedStackAdjust;
        _accState = AccumulatorState.Empty;
        _savedState = preservedSave;
        _lastLoadedLocalIndex = null;
        _lastStaticFieldAddress = null;
        _ldlocByteArrayLabel = null;
    }

    void EmitArrayScalar(ILInstruction source, bool index = false)
    {
        if (source.GetLdcValue() is int constant)
        {
            if (constant < (index ? 0 : sbyte.MinValue) || constant > byte.MaxValue)
                throw new TranspileException("Byte-array scalar operands must fit in one byte.", MethodName);
            Emit(index ? Opcode.LDX : Opcode.LDA, AddressMode.Immediate, unchecked((byte)constant));
        }
        else if (source.GetLdlocIndex() is int localIndex && Locals[localIndex].Address is int address)
            Emit(index ? Opcode.LDX : Opcode.LDA, AddressMode.Absolute, checked((ushort)address));
        else if (source.GetLdargIndex() is int parameter)
        {
            if (index) Emit(Opcode.PHA, AddressMode.Implied);
            Emit(Opcode.LDY, AddressMode.Immediate, checked((byte)ParameterOffset(parameter)));
            Emit(Opcode.LDA, AddressMode.IndirectIndexed, sp);
            if (index)
            {
                Emit(Opcode.TAX, AddressMode.Implied);
                Emit(Opcode.PLA, AddressMode.Implied);
            }
        }
        else if (source.OpCode == ILOpCode.Ldsfld && source.String is string field
            && StaticFieldAddresses.TryGetValue(field, out ushort fieldAddress))
            Emit(index ? Opcode.LDX : Opcode.LDA, AddressMode.Absolute, fieldAddress);
        else
            throw new TranspileException("Array operands must be materialized before byte-array emission.", MethodName);
    }

    bool TryEmitArrayParameterRead()
    {
        if (Instructions is null || Index < 2 ||
            TryResolveArrayLocal(Instructions[Index - 2]) is not { ArrayParameterIndex: not null } array)
            return false;
        RemoveArrayArgumentLoads(Instructions[Index - 2].Offset, preservePriorOperand: true);
        EmitArrayScalar(Instructions[Index - 1], index: true);
        EmitArrayParameterRead(array);
        Stack.Push(0);
        _runtimeValueInA = true;
        return true;
    }

    bool TryEmitArrayParameterStore()
    {
        if (Instructions is null || Index < 3 ||
            TryResolveArrayLocal(Instructions[Index - 3]) is not { ArrayParameterIndex: not null } array)
            return false;
        RemoveArrayArgumentLoads(Instructions[Index - 3].Offset);
        EmitArrayScalar(Instructions[Index - 1]);
        EmitArrayScalar(Instructions[Index - 2], index: true);
        EmitArrayParameterWrite(array);
        return true;
    }

    /// <summary>Loads the address of an array argument into A:X.</summary>
    void EmitArrayAddress(ILInstruction source)
    {
        var array = TryResolveArrayLocal(source);
        if (array?.ArrayParameterIndex is not null)
        {
            EmitArrayParameterPointer(array);
            Emit(Opcode.LDA, AddressMode.ZeroPage, ptr1);
            Emit(Opcode.LDX, AddressMode.ZeroPage, ptr1 + 1);
        }
        else if (array?.ArraySize > 0 && array.Address is int address)
        {
            Emit(Opcode.LDA, AddressMode.Immediate, (byte)address);
            Emit(Opcode.LDX, AddressMode.Immediate, (byte)(address >> 8));
        }
        else if (array?.LabelName is string label)
        {
            EmitWithLabel(Opcode.LDA, AddressMode.Immediate_LowByte, label);
            EmitWithLabel(Opcode.LDX, AddressMode.Immediate_HighByte, label);
        }
        else
            throw new TranspileException("Byte-array arguments must reference an existing fixed array.", MethodName);
    }

    /// <summary>
    /// Emits <c>multi_vram_buffer_horz/vert(byte[] data, byte len, ushort ppuAddress)</c>:
    /// data with pushax, len with pusha, and ppuAddress in A:X. ArrayOperandLowering
    /// reloads all three arguments immediately before the call.
    /// </summary>
    void EmitMultiVramBufferCall(string method)
    {
        if (Instructions is null || Index < 3)
            throw new TranspileException($"{method} call has no argument instructions.", MethodName);
        var data = Instructions[Index - 3];
        var length = Instructions[Index - 2];
        var address = Instructions[Index - 1];
        RemoveArrayArgumentLoads(data.Offset);

        EmitArrayAddress(data);
        EmitJSR("pushax");
        UsedMethods?.Add("pushax");
        _argStackAdjust += 2;
        EmitArrayScalar(length);
        EmitJSR("pusha");
        UsedMethods?.Add("pusha");
        _argStackAdjust += 1;

        if (address.GetLdcValue() is int constant)
        {
            if (constant is < 0 or > ushort.MaxValue)
                throw new TranspileException($"{method} address must fit in 16 bits.", MethodName);
            Emit(Opcode.LDA, AddressMode.Immediate, (byte)constant);
            Emit(Opcode.LDX, AddressMode.Immediate, (byte)(constant >> 8));
        }
        else if (address.GetLdlocIndex() is int index && Locals.TryGetValue(index, out var local)
            && local.Address is int localAddress)
        {
            Emit(Opcode.LDA, AddressMode.Absolute, checked((ushort)localAddress));
            if (local.IsWord)
                Emit(Opcode.LDX, AddressMode.Absolute, checked((ushort)(localAddress + 1)));
            else
                Emit(Opcode.LDX, AddressMode.Immediate, 0x00);
        }
        else
            throw new TranspileException($"{method} address must be materialized before the call.", MethodName);

        EmitJSR(method);
        _argStackAdjust -= 3;
        _lastByteArrayLabel = null;
        _lastByteArraySize = 0;
        _needsByteArrayLoadInCall = false;
        _immediateInA = null;
        _pokeLastValue = null;
    }

    bool TryEmitArrayParameterCall(string method)
    {
        if (!UserMethodArrayParameters.TryGetValue(method, out var parameters) ||
            !parameters.Contains(true))
            return false;
        if (_lastByteArrayLabel is not null)
            return false;
        if (Instructions is null || Index < parameters.Length)
            throw new TranspileException("Byte-array helper call has no argument instructions.", MethodName);

        int first = Index - parameters.Length;
        for (int i = 0; i < parameters.Length; i++)
            if (parameters[i] && TryResolveArrayLocal(Instructions[first + i])?.LabelName is not null)
                return false;
        if (UnsupportedArrayHelperSignatures.Contains(method))
            throw new TranspileException(ArrayOperandLowering.UnsupportedSignatureMessage, method);
        RemoveArrayArgumentLoads(Instructions[first].Offset);
        for (int i = 0; i < parameters.Length; i++)
        {
            var source = Instructions[first + i];
            if (parameters[i])
                EmitArrayAddress(source);
            else
                EmitArrayScalar(source);

            if (i < parameters.Length - 1)
            {
                string push = parameters[i] ? "pushax" : "pusha";
                EmitJSR(push);
                UsedMethods?.Add(push);
                _argStackAdjust += parameters[i] ? 2 : 1;
            }
        }
        EmitJSR(method);
        for (int i = 0; i < parameters.Length - 1; i++)
            _argStackAdjust -= parameters[i] ? 2 : 1;
        _pokeLastValue = null;
        return true;
    }

    bool TryStoreArrayAlias(ILInstruction instruction)
    {
        int? destination = instruction.GetStlocIndex();
        string? field = instruction.OpCode == ILOpCode.Stsfld ? instruction.String : null;
        if ((destination is null && field is null) || Instructions is null || Index == 0)
            return false;
        if (field is not null)
        {
            _byteCallValues ??= new ILValueAnalysis(Instructions, _reflectionCache, TryFinallyRegions);
            var inputs = _byteCallValues.Inputs[Index];
            if (inputs.Length == 1 && inputs[0] < 0 && StaticArrayAliases.ContainsKey(field) &&
                !ProvenStaticArrayStores.Contains(instruction.Offset))
                throw new TranspileException("A static array alias cannot change identity across unsupported control flow.", MethodName);
            if (inputs.Length == 1 && inputs[0] >= 0 &&
                TryResolveArrayLocal(Instructions[inputs[0]])?.ArrayParameterIndex is not null)
                throw new TranspileException("A static array alias must reference a fixed allocation, not a helper parameter.", MethodName);
        }
        var source = Instructions[Index - 1];
        var array = TryResolveArrayLocal(source);
        if (array is null || (array.ArraySize == 0 && array.LabelName is null && array.ArrayParameterIndex is null))
        {
            if (field is not null && StaticArrayAliases.ContainsKey(field) &&
                source.OpCode is ILOpCode.Newarr or ILOpCode.Ldtoken)
                throw new TranspileException("Reassigning an array alias to a different array is not supported.", MethodName);
            return false;
        }
        if (field is not null && array.ArrayParameterIndex is not null)
            throw new TranspileException("A static array alias must reference a fixed allocation, not a helper parameter.", MethodName);
        Local? existing = null;
        if (field is not null)
        {
            if (!StaticArrayAliases.TryGetValue(field, out existing))
                _staticFieldArrayLocals.TryGetValue(field, out existing);
        }
        else
            Locals.TryGetValue(destination!.Value, out existing);
        if (existing is not null &&
            (existing.ArraySize > 0 || existing.LabelName is not null || existing.ArrayParameterIndex is not null) &&
            (existing.Address != array.Address || existing.LabelName != array.LabelName ||
             existing.ArrayParameterIndex != array.ArrayParameterIndex))
            throw new TranspileException("Reassigning an array alias to a different array is not supported.", MethodName);
        RemoveArrayArgumentLoads(source.Offset);
        if (field is not null)
            StaticArrayAliases[field] = array;
        else
            Locals[destination!.Value] = array;
        Stack.Pop();
        previous = instruction.OpCode;
        return true;
    }
}
