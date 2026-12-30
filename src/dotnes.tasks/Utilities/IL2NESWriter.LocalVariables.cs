using System.Reflection.Metadata;
using dotnes.ObjectModel;
using static NES.NESLib;
using static dotnes.NESConstants;
using static dotnes.ObjectModel.Asm;
using Local = dotnes.LocalVariableManager.Local;

namespace dotnes;

/// <summary>
/// Local variable management — zero-page allocation, load/store operations.
/// </summary>
partial class IL2NESWriter
{
    /// <summary>
    /// Handles stloc after newarr: allocates a runtime array (byte[], ushort[], or struct[]).
    /// For struct arrays, allocates count * structSize bytes and records the struct type.
    /// For ushort arrays, allocates count * 2 bytes and marks the local as a word array.
    /// </summary>
    void HandleStlocAfterNewarr(int localIdx)
    {
        bool isStructArray = _pendingArrayType != null && StructLayouts.ContainsKey(_pendingArrayType);
        bool isUshortArray = _pendingArrayType is "UInt16";
        if (isStructArray)
        {
            int count = _pendingStructArrayCount;
            int structSize = GetStructSize(_pendingArrayType!);
            int totalBytes = count * structSize;
            // Use the pre-allocated base address from newarr
            ushort arrayAddr = _pendingStructArrayBase ?? (ushort)(local + LocalCount);
            if (_pendingStructArrayBase == null)
                LocalCount += totalBytes; // fallback: allocate now if not pre-allocated
            Locals[localIdx] = new Local(count, arrayAddr, ArraySize: totalBytes, StructArrayType: _pendingArrayType);
            _pendingStructArrayCount = 0;
            _pendingStructArrayBase = null;
            _pendingArrayType = null;
        }
        else if (isUshortArray)
        {
            int count = _pendingUshortArrayCount;
            int totalBytes = count * 2;
            ushort arrayAddr = _pendingUshortArrayBase ?? (ushort)(local + LocalCount);
            if (_pendingUshortArrayBase == null)
                LocalCount += totalBytes;
            Locals[localIdx] = new Local(count, arrayAddr, ArraySize: totalBytes, IsWord: true);
            _pendingUshortArrayCount = 0;
            _pendingUshortArrayBase = null;
            _pendingArrayType = null;
        }
        else
        {
            int arraySize = Stack.Count > 0 ? Stack.Pop() : 0;
            ushort arrayAddr = (ushort)(local + LocalCount);
            LocalCount += arraySize;
            Locals[localIdx] = new Local(arraySize, arrayAddr, ArraySize: arraySize);

            // If this stloc follows a dup+stelem inline init, record the element
            // values for compile-time resolution by HandleLdelemU1.
            if (_pendingInlineArrayInit && _pendingInlineElements.Count > 0)
            {
                var elements = new Dictionary<int, int>();
                foreach (var (idx, val) in _pendingInlineElements)
                    elements[idx] = val;
                _inlineArrayElements[localIdx] = elements;
                _pendingInlineElements.Clear();
            }
        }
    }

    void WriteStloc(Local local, bool isNewAllocation = true)
    {
        if (local.Address is null)
            throw new ArgumentNullException(nameof(local.Address));

        _firstAndAfterPadPoll = false;
        var inputs = _numericValues?.Inputs[Index];
        int producer = inputs is { Length: 1 } ? inputs[0] : -1;
        bool valueIsWord = _ushortInAX || HasFoldedNametableAddressInAX(inputs == null ? Index - 1 : producer);
        if (local.IsWord && !valueIsWord && SignedNumericType(NumericType(producer)))
        {
            if (Instructions![producer].GetLdcValue() is int constant)
                Emit(Opcode.LDX, AddressMode.Immediate, (byte)(constant >> 8));
            else
                EmitNumericExtension(signed: true);
            valueIsWord = true;
        }
        _ushortInAX = false;

        // Detect the "two pending IL stack values" pattern produced when
        // Roslyn keeps the second computed value on the IL stack across a
        // stloc, e.g.:
        //   x1 = (byte)nx;
        //   y1 = (byte)ny;   // ny was computed earlier, never stored
        // becomes IL:
        //   ldloc nx; conv.u1; stloc x1; conv.u1; stloc y1
        // with ny already on the evaluation stack BELOW nx. WriteLdloc saves
        // the runtime ny to TEMP ($17) before loading nx into A, but the
        // subsequent stloc would otherwise reuse A (still nx) for both stores.
        // When we see the buffer pattern [STA $TEMP, LDA absolute, STA absolute],
        // this stloc must consume the saved TEMP value instead of A.
        if (!local.IsWord && local.Value <= byte.MaxValue
            && local.LabelName is null && CurrentBlock is { } block
            && block.Count >= 3)
        {
            var last = block[block.Count - 1];
            var prev = block[block.Count - 2];
            var prev2 = block[block.Count - 3];
            if (last.Opcode == Opcode.STA && last.Mode == AddressMode.Absolute
                && prev.Opcode == Opcode.LDA && prev.Mode == AddressMode.Absolute
                && prev2.Opcode == Opcode.STA && prev2.Mode == AddressMode.ZeroPage
                && prev2.Operand is ImmediateOperand tempOp && tempOp.Value == (byte)NESConstants.TEMP)
            {
                if (isNewAllocation) LocalCount += 1;
                Emit(Opcode.LDA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                Emit(Opcode.STA, AddressMode.Absolute, (ushort)local.Address);
                _runtimeValueInA = false;
                _savedRuntimeToTemp = false;
                _immediateInA = null;
                return;
            }
        }

        if (_ntadrRuntimeResult)
        {
            // NTADR result is in TEMP ($17 = hi) and TEMP2 ($19 = lo)
            // Store both bytes to the ushort local
            if (isNewAllocation) LocalCount += 2;
            int ntadrProducer = _ntadrRuntimeProducer;
            bool remainsOnStack = _numericValues?.Outputs[Index] is { Length: > 0 } outputs
                && outputs[outputs.Length - 1] == ntadrProducer;
            if (remainsOnStack)
            {
                EmitLoadNametableAddressIntoAX();
                Emit(Opcode.STA, AddressMode.Absolute, (ushort)local.Address);
                Emit(Opcode.STX, AddressMode.Absolute, (ushort)(local.Address + 1));
                _ntadrRuntimeResult = false;
                _verifiedWordResults.Add(ntadrProducer);
                _runtimeValueInA = true;
                _ushortInAX = true;
                _immediateInA = null;
            }
            else
            {
                Emit(Opcode.LDA, AddressMode.ZeroPage, TEMP2);
                Emit(Opcode.STA, AddressMode.Absolute, (ushort)local.Address);
                Emit(Opcode.LDA, AddressMode.ZeroPage, TEMP);
                Emit(Opcode.STA, AddressMode.Absolute, (ushort)(local.Address + 1));
                _ntadrRuntimeResult = false;
                _runtimeValueInA = false;
                _immediateInA = null;
            }
        }
        else if (_runtimeValueInA)
        {
            if (local.IsWord)
            {
                // A=lo, X=hi from a ushort-returning function — store both bytes
                if (isNewAllocation) LocalCount += 2;
                if (!valueIsWord)
                    Emit(Opcode.LDX, AddressMode.Immediate, 0);
                Emit(Opcode.STA, AddressMode.Absolute, (ushort)local.Address);
                Emit(Opcode.STX, AddressMode.Absolute, (ushort)(local.Address + 1));
            }
            else
            {
                // A has the runtime value — just store it
                if (isNewAllocation) LocalCount += 1;
                Emit(Opcode.STA, AddressMode.Absolute, (ushort)local.Address);
            }
            bool duplicatedRemainsOnStack = producer >= 0
                && _numericValues?.Outputs[Index] is { Length: > 0 } outputs
                && outputs[outputs.Length - 1] == producer;
            if (local.IsWord && valueIsWord && duplicatedRemainsOnStack)
            {
                _runtimeValueInA = true;
                _ushortInAX = true;
                if (_dupPreservedUshortHi && Array.IndexOf(_numericValues!.Outputs[Index], producer) == _numericValues.Outputs[Index].Length - 1)
                    _dupPreservedUshortHi = false;
            }
            else if (!local.IsWord && duplicatedRemainsOnStack)
            {
                _runtimeValueInA = true;
            }
            else
            {
                _runtimeValueInA = false;
            }
            _savedRuntimeToTemp = false;
            _immediateInA = null;
        }
        else if (local.IsWord)
        {
            if (isNewAllocation) LocalCount += 2;
            Emit(Opcode.STA, AddressMode.Absolute, (ushort)local.Address);
            if (valueIsWord)
            {
                Emit(Opcode.STX, AddressMode.Absolute, (ushort)(local.Address + 1));
                _immediateInA = null;
                // STA/STX leave a duplicated value available to the next consumer.
                if (producer >= 0 && _numericValues?.Outputs[Index] is { Length: > 0 } outputs
                    && outputs[outputs.Length - 1] == producer)
                {
                    _ushortInAX = true;
                    // A:X now tracks the last copy; a stale dup marker would make a later byte shift use X.
                    if (_dupPreservedUshortHi && Array.IndexOf(outputs, producer) == outputs.Length - 1)
                        _dupPreservedUshortHi = false;
                }
            }
            else
            {
                Emit(Opcode.LDA, AddressMode.Immediate, 0x00);
                Emit(Opcode.STA, AddressMode.Absolute, (ushort)(local.Address + 1));
                _immediateInA = 0x00;
            }
        }
        else if (local.Value <= byte.MaxValue)
        {
            if (isNewAllocation) LocalCount += 1;
            if (DeferredByteArrayMode)
            {
                // New pattern: just emit STA (keep the LDA from WriteLdc)
                Emit(Opcode.STA, AddressMode.Absolute, (ushort)local.Address);
                // STA doesn't change A, so _immediateInA stays valid
                _needsByteArrayLoadInCall = true;
            }
            else
            {
                if (LastLDA)
                {
                    // Store scalar local: remove previous LDA #constant, re-emit with STA
                    RemoveLastInstructions(1);
                    Emit(Opcode.LDA, AddressMode.Immediate, (byte)local.Value);
                    Emit(Opcode.STA, AddressMode.Absolute, (ushort)local.Address);
                    if (_lastByteArrayLabel != null)
                    {
                        // Byte array address needs to be in A:X for upcoming call — use label resolution
                        EmitWithLabel(Opcode.LDA, AddressMode.Immediate_LowByte, _lastByteArrayLabel);
                        EmitWithLabel(Opcode.LDX, AddressMode.Immediate_HighByte, _lastByteArrayLabel);
                        _byteArrayAddressEmitted = true;
                    }
                }
                else
                {
                    // Previous instruction loaded a value into A (e.g., ldloc from another local)
                    // Don't remove it — just emit STA to store it
                    Emit(Opcode.STA, AddressMode.Absolute, (ushort)local.Address);
                }
                _immediateInA = null;
                if (_lastByteArrayLabel == null
                    && producer >= 0
                    && _numericValues?.Outputs[Index] is { Length: > 0 } outputs
                    && outputs[outputs.Length - 1] == producer)
                {
                    _runtimeValueInA = true;
                }
            }
        }
        else if (local.Value <= ushort.MaxValue)
        {
            if (isNewAllocation) LocalCount += 2;
            // Remove the previous LDX + LDA instructions (2 instructions = 4 bytes)
            RemoveLastInstructions(2);
            Emit(Opcode.LDX, AddressMode.Immediate, (byte)(local.Value >> 8));
            Emit(Opcode.LDA, AddressMode.Immediate, (byte)(local.Value & 0xFF));
            Emit(Opcode.STA, AddressMode.Absolute, (ushort)local.Address);
            Emit(Opcode.STX, AddressMode.Absolute, (ushort)(local.Address + 1));
            _immediateInA = null;
        }
        else
        {
            throw new TranspileException($"Local variable holds a constant value ({local.Value}) that exceeds the maximum supported size of ushort ({ushort.MaxValue}). Only byte and ushort values are supported on the NES.", MethodName);
        }
    }

    void WriteLdc(ushort operand)
    {
        _lastStaticFieldAddress = null;
        // Check if next instruction can handle the constant directly with A's current value
        bool nextIsAddSub = Instructions is not null && Index + 1 < Instructions.Length &&
            Instructions[Index + 1].OpCode is ILOpCode.Add or ILOpCode.Sub;
        if (nextIsAddSub && (LastLDA || _ushortInAX))
        {
            // Keep the current operand in A:X, including word locals ending in LDX.
            Stack.Push(operand);
            return;
        }
        // When A:X holds a ushort and next instruction is Div/Rem, preserve A:X
        if (_ushortInAX && Instructions is not null && Index + 1 < Instructions.Length &&
            Instructions[Index + 1].OpCode is ILOpCode.Div or ILOpCode.Rem)
        {
            Stack.Push(operand);
            return;
        }

        if (_runtimeValueInA)
        {
            if (IsDefaultCallArgPush())
            {
                if (_ushortInAX)
                {
                    EmitJSR("pushax");
                    UsedMethods?.Add("pushax");
                    _argStackAdjust += 2;
                    _ushortInAX = false;
                }
                else
                {
                    EmitJSR("pusha");
                    _argStackAdjust++;
                }
                _runtimeValueInA = false;
                // Fall through to emit LDX/LDA #constant
            }
            else
            {
                // Don't emit LDX/LDA — the runtime value in A (and possibly X) must be preserved.
                // The constant is tracked on the Stack for the next operation (AND, OR, XOR, Add, Sub, etc.)
                Stack.Push(operand);
                return;
            }
        }

        // When A:X already hold a 16-bit value (from a word local load) and the next
        // instruction is a branch comparison, keep A:X intact so the branch handler
        // can emit a proper 16-bit comparison sequence.
        if (_ushortInAX && NextIsBranchComparison())
        {
            Stack.Push(operand);
            return;
        }

        if (LastLDA)
        {
            EmitJSR("pusha");
            if (IsDefaultCallArgPush())
                _argStackAdjust++;
        }
        Emit(Opcode.LDX, AddressMode.Immediate, checked((byte)(operand >> 8)));
        Emit(Opcode.LDA, AddressMode.Immediate, checked((byte)(operand & 0xff)));
        _ushortInAX = true;
        Stack.Push(operand);
    }

    void WriteLdc(byte operand)
    {
        if (IsDeferredLeftConstant(Index, out _))
        {
            Stack.Push(operand);
            return;
        }
        if (_ushortInAX)
        {
            // Check if the next instruction can handle A:X directly
            bool nextIsShift = Instructions is not null && Index + 1 < Instructions.Length &&
                Instructions[Index + 1].OpCode is ILOpCode.Shr or ILOpCode.Shr_un or ILOpCode.Shl;
            // When A:X holds a ushort, the next Add/Sub/Mul/Div/Rem should operate on
            // A:X directly — no need to push to the C stack first. This matches the
            // behavior of WriteLdc(ushort) which also skips pushax for Add/Sub.
            bool nextIsAddSub = Instructions is not null && Index + 1 < Instructions.Length &&
                Instructions[Index + 1].OpCode is ILOpCode.Add or ILOpCode.Sub;
            bool nextIsDivRem = Instructions is not null && Index + 1 < Instructions.Length &&
                Instructions[Index + 1].OpCode is ILOpCode.Div or ILOpCode.Rem;
            bool nextIsMultiply = Instructions is not null && Index + 1 < Instructions.Length &&
                Instructions[Index + 1].OpCode == ILOpCode.Mul;
            bool nextIsBitwise = Instructions is not null && Index + 1 < Instructions.Length &&
                Instructions[Index + 1].OpCode is ILOpCode.And or ILOpCode.Or or ILOpCode.Xor;
            if (nextIsShift || nextIsAddSub || nextIsMultiply || nextIsDivRem || nextIsBitwise || NextIsBranchComparison())
            {
                // Keep A:X intact — the operator/branch will handle the 16-bit value
                Stack.Push(operand);
                return;
            }
            // A:X holds a 16-bit value — push both bytes via pushax
            EmitJSR("pushax");
            UsedMethods?.Add("pushax");
            if (IsDefaultCallArgPush())
                _argStackAdjust += 2;
            _ushortInAX = false;
            _immediateInA = null;
            if (Instructions is not null && Index + 1 < Instructions.Length
                && Instructions[Index + 1] is { OpCode: ILOpCode.Call, String: nameof(bcd_add) })
                _runtimeValueInA = false;
        }
        if (_runtimeValueInA)
        {
            // Check if this constant is an argument for a multi-arg call that
            // uses the default call path. If so, push the runtime value to the
            // cc65 stack and emit the constant load instead of deferring.
            if (IsDefaultCallArgPush())
            {
                EmitJSR("pusha");
                _argStackAdjust++;
                _runtimeValueInA = false;
                // Fall through to emit LDA #constant
            }
            else
            {
                // Don't emit LDA — the runtime value in A must be preserved.
                // The constant is tracked on the Stack for the next operation (AND, ADD, SUB, etc.)
                Stack.Push(operand);
                return;
            }
        }
        else if (LastLDA)
        {
            EmitJSR("pusha");
            if (IsDefaultCallArgPush())
                _argStackAdjust++;
            _immediateInA = null;
        }
        if (DeferredByteArrayMode && _immediateInA.HasValue && _immediateInA.Value == operand)
        {
            // A already has this value, skip the LDA
            Stack.Push(operand);
            return;
        }
        Emit(Opcode.LDA, AddressMode.Immediate, operand);
        _immediateInA = operand;
        Stack.Push(operand);
    }

    /// <summary>
    /// Returns true if the named method uses the default Call path (no dedicated
    /// intrinsic handler) and could accept multiple arguments via the cc65 stack.
    /// When true, load instructions must emit JSR pusha between arguments.
    /// </summary>
    bool IsDefaultCallPathTarget(string? callTarget)
    {
        if (callTarget == null) return false;
        if (UserMethodNames.Contains(callTarget) || ExternMethodNames.Contains(callTarget)) return true;
        // NESLib methods that use the default Call path (no dedicated intrinsic handler)
        return IsDefaultNesLibCallPathTarget(callTarget);
    }

    internal static bool IsDefaultNesLibCallPathTarget(string? callTarget) =>
        callTarget is nameof(rect_overlap) or nameof(sprite_overlap)
            or nameof(pal_col) or nameof(pal_fade_to)
            or nameof(get_ppu_addr) or nameof(get_at_addr)
            or nameof(one_vram_buffer) or nameof(vram_fill)
            or nameof(sfx_play);

    bool IsClosureContextLoad(ILInstruction instruction) =>
        instruction.OpCode is ILOpCode.Ldloca or ILOpCode.Ldloca_s or ILOpCode.Ldarga or ILOpCode.Ldarga_s
        || (ClosureArgIndex >= 0 && NumericArgIndex(instruction) == ClosureArgIndex);

    bool IsSimpleValueLoad(ILInstruction instruction)
    {
        if (IsClosureContextLoad(instruction))
            return false;
        return instruction.OpCode is ILOpCode.Ldloc_0 or ILOpCode.Ldloc_1
            or ILOpCode.Ldloc_2 or ILOpCode.Ldloc_3 or ILOpCode.Ldloc_s or ILOpCode.Ldloc
            or ILOpCode.Ldarg_0 or ILOpCode.Ldarg_1 or ILOpCode.Ldarg_2
            or ILOpCode.Ldarg_3 or ILOpCode.Ldarg_s or ILOpCode.Ldarg
            or ILOpCode.Ldc_i4_0 or ILOpCode.Ldc_i4_1 or ILOpCode.Ldc_i4_2
            or ILOpCode.Ldc_i4_3 or ILOpCode.Ldc_i4_4 or ILOpCode.Ldc_i4_5
            or ILOpCode.Ldc_i4_6 or ILOpCode.Ldc_i4_7 or ILOpCode.Ldc_i4_8
            or ILOpCode.Ldc_i4 or ILOpCode.Ldc_i4_s or ILOpCode.Ldc_i4_m1
            or ILOpCode.Ldsfld;
    }

    bool IsDefaultCallArgPush() => ScanForUpcomingMultiArgCall() || IsNextCallToDefaultPathTarget();

    void RestoreArgStackAdjustAfterCall(string operand)
    {
        int popped = GetCalleePoppedStackBytes(operand);
        if (popped > 0)
            _argStackAdjust = Math.Max(0, _argStackAdjust - popped);
    }

    int GetCalleePoppedStackBytes(string operand)
    {
        if (!IsDefaultCallPathTarget(operand))
            return 0;
        int argCount = _reflectionCache.GetNumberOfArguments(operand);
        if (argCount <= 1)
            return 0;
        if (Instructions != null && _numericValues?.Inputs[Index] is { Length: >= 2 } inputs)
        {
            int bytes = 0;
            int lastPhysical = inputs.Length - 1;
            while (lastPhysical >= 0 && inputs[lastPhysical] >= 0 && IsClosureContextLoad(Instructions[inputs[lastPhysical]]))
                lastPhysical--;
            for (int i = 0; i < lastPhysical; i++)
            {
                if (inputs[i] < 0 || IsClosureContextLoad(Instructions[inputs[i]]))
                    continue;
                var argType = NumericType(inputs[i]);
                bytes += argType is PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.Int16 ? 2 : 1;
            }
            return bytes;
        }
        return argCount - 1;
    }

    /// <summary>
    /// Returns true if the label refers to a cc65 stack helper routine
    /// (push/pop/stack-adjust), as opposed to a NESLib function call.
    /// Used by NTADR backward scans to avoid matching pusha instructions
    /// that were consumed by a preceding function call.
    /// </summary>
    static bool IsCC65StackHelper(string label) => label is
        "pusha" or "pushax" or "popa" or "popax"
        or "incsp1" or "incsp2" or "addysp" or "decsp4";

    /// <summary>
    /// Returns true if there's evidence of a separate "x" argument load in the block
    /// prior to <paramref name="lastIndex"/>. Used by the NTADR_* handler to disambiguate
    /// the runtime-y case (where lastInstr is the y load and x was loaded earlier) from
    /// the runtime-x case (where lastInstr IS the x load and the constant y was skipped
    /// by WriteLdc because _runtimeValueInA was already true).
    ///
    /// Evidence is either a JSR to a stack-push helper (pusha/pushax) — meaning x was
    /// preserved on the cc65 stack — or another LDA Absolute/AbsoluteX/AbsoluteY earlier
    /// in the block. We stop scanning at a JSR to any non-helper subroutine, since that
    /// would have consumed earlier pushes.
    /// </summary>
    static bool HasSeparateXLoadBefore(Block block, int lastIndex)
    {
        for (int i = lastIndex - 1; i >= 0; i--)
        {
            var instr = block[i];
            if (instr.Opcode == Opcode.JSR && instr.Operand is LabelOperand lbl)
            {
                if (lbl.Label is "pusha" or "pushax")
                    return true;
                if (!IsCC65StackHelper(lbl.Label))
                    return false;
            }
            else if (instr.Opcode == Opcode.LDA
                && (instr.Mode == AddressMode.Absolute
                    || instr.Mode == AddressMode.AbsoluteX
                    || instr.Mode == AddressMode.AbsoluteY))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Scans ahead from the current IL index to determine if we're loading
    /// arguments for a multi-arg call that uses the default call path.
    /// Returns true if pusha should be emitted to preserve A before the next load.
    /// </summary>
    bool ScanForUpcomingMultiArgCall()
    {
        if (Instructions is null || Index + 1 >= Instructions.Length)
            return false;
        // PrepareNametableColumn saves this value; the next load starts the NTADR row.
        if (_nametableRows?.ContainsKey(Index + 1) == true)
            return false;

        if (!IsSimpleValueLoad(Instructions[Index + 1]))
            return false;

        int depth = 1;
        for (int scan = Index + 2; scan < Instructions.Length; scan++)
        {
            var scanInstr = Instructions[scan];
            var scanOp = scanInstr.OpCode;
            if (scanOp == ILOpCode.Call)
            {
                return IsDefaultCallPathTarget(scanInstr.String);
            }
            if (IsSimpleValueLoad(scanInstr))
            {
                depth++;
                continue;
            }
            if (scanOp is ILOpCode.Add or ILOpCode.Sub
                or ILOpCode.Mul or ILOpCode.Div or ILOpCode.Div_un
                or ILOpCode.Rem or ILOpCode.Rem_un
                or ILOpCode.And or ILOpCode.Or or ILOpCode.Xor
                or ILOpCode.Shl or ILOpCode.Shr or ILOpCode.Shr_un)
            {
                depth--;
                if (depth <= 0) break;
                continue;
            }
            // ldelem_u1/u2 consumes 2 (array ref + index) and produces 1 element.
            // The preceding loads already incremented depth for those 2, so net -1.
            if (scanOp is ILOpCode.Ldelem_u1 or ILOpCode.Ldelem_u2)
            {
                depth--;
                if (depth <= 0) break;
                continue;
            }
            // stloc consumes the top value (stores to a local variable).
            // Intermediate stores don't consume our value — they store values
            // that were loaded above us. depth can temporarily reach 0 (empty
            // above us) and then rise again when new values are loaded later.
            if (scanOp is ILOpCode.Stloc_0 or ILOpCode.Stloc_1
                or ILOpCode.Stloc_2 or ILOpCode.Stloc_3 or ILOpCode.Stloc_s)
            {
                depth--;
                if (depth < 0) break;
                continue;
            }
            if (scanOp is ILOpCode.Conv_u1 or ILOpCode.Conv_i4
                or ILOpCode.Conv_u2 or ILOpCode.Conv_i2
                or ILOpCode.Conv_i1 or ILOpCode.Conv_u4)
                continue;
            // branches/returns/unknown ops mean we can't scan further
            break;
        }
        return false;
    }

    /// <summary>
    /// Returns true if the very next IL instruction (after any trivial conversions)
    /// is a Call to a default-path target.
    /// Used by load handlers to determine if a value is the last arg before a call
    /// (when _runtimeValueInA is true and the preceding runtime value must be pushed first).
    /// </summary>
    bool IsNextCallToDefaultPathTarget()
    {
        if (Instructions is null)
            return false;
        int scan = Index + 1;
        while (scan < Instructions.Length && Instructions[scan].OpCode is ILOpCode.Conv_u1
            or ILOpCode.Conv_i4 or ILOpCode.Conv_u2 or ILOpCode.Conv_i2
            or ILOpCode.Conv_i1 or ILOpCode.Conv_u4)
            scan++;
        if (scan >= Instructions.Length || Instructions[scan].OpCode != ILOpCode.Call)
            return false;
        return IsDefaultCallPathTarget(Instructions[scan].String);
    }

    void WriteLdloc(Local local)
    {
        // Save the current ushort (A:X) when loading another word local that will
        // be used for 16-bit arithmetic. In single-pass mode, only save when the
        // next IL opcode is Add/Sub to avoid breaking call pattern-matching.
        // In unit-test mode (no Instructions), save unconditionally when both
        // values are words.
        bool needSaveUshort = false;
        if (_ushortInAX && local.Address.HasValue && local.IsWord)
        {
            if (Instructions is not null && Index + 1 < Instructions.Length)
            {
                var nextOp = Instructions[Index + 1].OpCode;
                if (nextOp is ILOpCode.Add or ILOpCode.Sub)
                    needSaveUshort = true;
            }
            else if (Instructions is null)
            {
                needSaveUshort = true;
            }
        }
        _ushortInAX = false;
        _savedConstantViaPusha = false;
        _lastStaticFieldAddress = null;
        if (needSaveUshort)
        {
            Emit(Opcode.STA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
            Emit(Opcode.STX, AddressMode.ZeroPage, (byte)NESConstants.TEMP2);
            _savedUshortToTemp = true;
        }
        if (local.LabelName is not null)
        {
            // This local holds a byte array label reference
            EmitWithLabel(Opcode.LDA, AddressMode.Immediate_LowByte, local.LabelName);
            EmitWithLabel(Opcode.LDX, AddressMode.Immediate_HighByte, local.LabelName);
            EmitJSR("pushax");
            UsedMethods?.Add("pushax");
            Emit(Opcode.LDX, AddressMode.Immediate, (byte)(local.Value >> 8));
            Emit(Opcode.LDA, AddressMode.Immediate, (byte)(local.Value & 0xFF)); // Size of array (16-bit)
            _immediateInA = (byte)(local.Value & 0xFF);
            _ldlocByteArrayLabel = local.LabelName;
        }
        else if (local.Address is not null)
        {
            // This is actually a local variable
            if (local.IsWord)
            {
                if (!needSaveUshort && (LastLDA || _runtimeValueInA))
                {
                    EmitJSR("pusha");
                    if (IsDefaultCallArgPush())
                        _argStackAdjust++;
                    _savedConstantViaPusha = true;
                }
                Emit(Opcode.LDA, AddressMode.Absolute, (ushort)local.Address);
                Emit(Opcode.LDX, AddressMode.Absolute, (ushort)(local.Address + 1));
                _immediateInA = null;
                _ushortInAX = true;
            }
            else if (local.Value <= byte.MaxValue)
            {
                // NOTE: #371 added a wasUshortInAX guard here to skip pusha when a
                // ushort constant was previously loaded into A:X. That guard was too
                // broad and broke all samples (blue screen). Reverted until a more
                // targeted fix can distinguish cases where pusha is truly unnecessary
                // (ushort tracked on stack, consumed by HandleAddSub) from cases where
                // it IS needed (A holds a value that will be clobbered by this LDA).
                if (_runtimeValueInA && !LastLDA)
                {
                    if (IsDefaultCallArgPush())
                    {
                        EmitJSR("pusha");
                        _argStackAdjust++;
                        _runtimeValueInA = false;
                    }
                    else
                    {
                        Emit(Opcode.STA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                        _savedRuntimeToTemp = true;
                    }
                }
                else if (LastLDA)
                {
                    EmitJSR("pusha");
                    if (IsDefaultCallArgPush())
                        _argStackAdjust++;
                    _savedConstantViaPusha = true;
                }
                Emit(Opcode.LDA, AddressMode.Absolute, (ushort)local.Address);
                _immediateInA = null;
                // Look ahead: if the next instruction loads another value and the
                // upcoming Call uses the default call path (user-defined or NESLib
                // methods without dedicated intrinsic handlers), push the current A
                // value to the cc65 stack so it survives the next load.
                if (ScanForUpcomingMultiArgCall())
                {
                    EmitJSR("pusha");
                    _argStackAdjust++;
                    _runtimeValueInA = false;
                }
            }
            else if (local.Value <= ushort.MaxValue)
            {
                EmitJSR("pusha");
                if (IsDefaultCallArgPush())
                    _argStackAdjust++;
                Emit(Opcode.LDA, AddressMode.Absolute, (ushort)local.Address);
                Emit(Opcode.LDX, AddressMode.Absolute, (ushort)(local.Address + 1));
                _immediateInA = null;
                _ushortInAX = true;
            }
            else
            {
                throw new TranspileException($"Local variable holds a constant value ({local.Value}) that exceeds the maximum supported size of ushort ({ushort.MaxValue}). Only byte and ushort values are supported on the NES.", MethodName);
            }
        }
        else
        {
            // This is more like an inline constant value
            Emit(Opcode.LDA, AddressMode.Immediate, (byte)(local.Value & 0xff));
            Emit(Opcode.LDX, AddressMode.Immediate, (byte)(local.Value >> 8));
            EmitJSR("pushax");
            UsedMethods?.Add("pushax");
            Emit(Opcode.LDX, AddressMode.Immediate, 0x00);
            Emit(Opcode.LDA, AddressMode.Immediate, 0x40);
            _immediateInA = 0x40;
        }
        Stack.Push(local.Value);
    }

    void WriteStarg(int argIndex)
    {
        if (argIndex < 0 || argIndex >= MethodParamCount
            || _numericTypes == null || argIndex >= _numericTypes.Parameters.Length
            || _numericTypes.Parameters[argIndex] is not (PrimitiveTypeCode.Byte or PrimitiveTypeCode.SByte))
            throw new TranspileException("Argument assignment requires a by-value byte or sbyte parameter.", MethodName);

        Emit(Opcode.LDY, AddressMode.Immediate, checked((byte)ParameterOffset(argIndex)));
        Emit(Opcode.STA, AddressMode.IndirectIndexed, sp);
        Stack.Pop();
        int valueProducer = _numericValues?.Inputs[Index] is { Length: 1 } inputs ? inputs[0] : -1;
        bool remainsOnStack = valueProducer >= 0
            && _numericValues?.Outputs[Index] is { Length: > 0 } outputs
            && outputs[outputs.Length - 1] == valueProducer;
        _accState = remainsOnStack ? AccumulatorState.Runtime : AccumulatorState.Empty;
        _savedState = SavedValueState.None;
        _ntadrRuntimeResult = false;
        // Any live pad value crossing this store has already been materialized.
        _padPollResultAvailable = false;
        _firstAndAfterPadPoll = false;
        _lastLoadedLocalIndex = null;
        _lastStaticFieldAddress = null;
    }

    void WriteLdarg(int argIndex)
    {
        if (MethodParamCount == 0)
            throw new InvalidOperationException("ldarg used but MethodParamCount is 0");

        if (_ushortInAX && IsDefaultCallArgPush())
        {
            EmitJSR("pushax");
            UsedMethods?.Add("pushax");
            _argStackAdjust += 2;
            _ushortInAX = false;
            _runtimeValueInA = false;
        }
        else if (_runtimeValueInA && !LastLDA)
        {
            if (IsDefaultCallArgPush())
            {
                EmitJSR("pusha");
                _argStackAdjust++;
                _runtimeValueInA = false;
            }
            else
            {
                // Save return value to TEMP (not pusha — would shift arg offsets)
                Emit(Opcode.STA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                _savedRuntimeToTemp = true;
            }
        }
        else if (LastLDA)
        {
            EmitJSR("pusha");
            _argStackAdjust++;
        }

        // Calculate cc65 stack offset considering byte[] params take 2 bytes
        int offset = _argStackAdjust;
        for (int j = argIndex + 1; j < MethodParamCount; j++)
            offset += (j < ParamIsArray.Length && ParamIsArray[j]) ? 2 : 1;

        bool isArray = argIndex < ParamIsArray.Length && ParamIsArray[argIndex];
        if (isArray)
        {
            // byte[] param: load 16-bit pointer into A:X (lo in A, hi in X)
            Emit(Opcode.LDY, AddressMode.Immediate, (byte)(offset + 1));
            Emit(Opcode.LDA, AddressMode.IndirectIndexed, (byte)sp); // high byte
            Emit(Opcode.TAX, AddressMode.Implied);                   // X = high byte
            Emit(Opcode.LDY, AddressMode.Immediate, (byte)offset);
            Emit(Opcode.LDA, AddressMode.IndirectIndexed, (byte)sp); // A = low byte
            _ushortInAX = true;
        }
        else
        {
            Emit(Opcode.LDY, AddressMode.Immediate, (byte)offset);
            Emit(Opcode.LDA, AddressMode.IndirectIndexed, (byte)sp);
            _ushortInAX = false;
        }
        _immediateInA = null;
        _runtimeValueInA = true;
        _lastLoadedLocalIndex = null;
        Stack.Push(0); // placeholder for runtime value

        if (!isArray && ScanForUpcomingMultiArgCall())
        {
            EmitJSR("pusha");
            _argStackAdjust++;
            _runtimeValueInA = false;
        }
    }
}
