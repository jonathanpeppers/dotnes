using System.Reflection.Metadata;
using dotnes.ObjectModel;
using static NES.NESLib;
using static dotnes.NESConstants;
using static dotnes.ObjectModel.Asm;
using Local = dotnes.LocalVariableManager.Local;

namespace dotnes;

/// <summary>
/// Arithmetic and branching — add/sub optimization, branch comparison, multiply.
/// </summary>
partial class IL2NESWriter
{
    /// <summary>
    /// Emits a CMP instruction for branch comparison.
    /// Peeks at the last emitted instruction: if it's LDA with Absolute/ZeroPage mode
    /// (runtime variable), uses CMP $addr. Otherwise removes the LDA #imm and uses CMP #imm.
    /// stackValue is the value popped from IL stack (correct for constants, 0 for runtime).
    /// For &lt;= and &gt; comparisons, pass adjustValue=1 to adjust a constant or make
    /// the runtime comparison carry represent strict greater-than.
    /// Returns true if the comparison was emitted. Returns false if stackValue+adjustValue
    /// overflows a byte (&gt; 255), meaning the caller must handle the always-true/false case.
    /// </summary>
    bool EmitBranchCompare(int stackValue, int adjustValue = 0)
    {
        int compareValue = stackValue + adjustValue;

        var block = CurrentBlock!;
        if (block.Count > 0)
        {
            var lastInstr = block[block.Count - 1];

            // Handle indexed array access: LDA array,X from ldelem.u1
            // Pattern: LDA value1; LDX index; LDA array,X → convert last to CMP array,X
            // Only apply when there's a prior value in A to compare against. Check the
            // instruction before LDX: if it's an LDA (loaded a comparison value) or STA to
            // TEMP (saved a runtime value for comparison), A retains a meaningful comparison
            // value through the LDX. Otherwise, the LDA array,X IS the value to compare
            // against a constant (from dup+ldc+bne pattern after ldelem).
            if (lastInstr.Opcode == Opcode.LDA
                && lastInstr.Mode == AddressMode.AbsoluteX
                && lastInstr.Operand is AbsoluteOperand idxOp)
            {
                bool hasPriorCompareValue = false;
                if (block.Count >= 3)
                {
                    var beforeLdx = block[block.Count - 3];
                    hasPriorCompareValue = beforeLdx.Opcode == Opcode.LDA
                        || (beforeLdx.Opcode == Opcode.STA && _savedRuntimeToTemp);
                }

                if (hasPriorCompareValue)
                {
                    // Replace LDA array,X with CMP array,X — A still has value1 from earlier
                    RemoveLastInstructions(1);
                    Emit(Opcode.CMP, AddressMode.AbsoluteX, idxOp.Address);
                    if (adjustValue != 0)
                        EmitStrictComparisonCarry();
                }
                else
                {
                    // A holds the runtime value from LDA array,X — compare with the constant
                    if (compareValue > 255 || compareValue < 0)
                        return false;
                    Emit(Opcode.CMP, AddressMode.Immediate, (byte)compareValue);
                }
                return true;
            }

            if (lastInstr.Opcode == Opcode.LDA
                && lastInstr.Mode is AddressMode.Absolute or AddressMode.ZeroPage
                && lastInstr.Operand is AbsoluteOperand cmpAbsOp)
            {
                // Detect two-runtime-values: either _savedRuntimeToTemp was set,
                // or the preceding instruction is also LDA Absolute/ZeroPage.
                bool twoRuntimeValues = _savedRuntimeToTemp;
                if (!twoRuntimeValues && block.Count >= 2)
                {
                    var prevInstr = block[block.Count - 2];
                    twoRuntimeValues = prevInstr.Opcode == Opcode.LDA
                        && prevInstr.Mode is AddressMode.Absolute or AddressMode.ZeroPage;
                }

                if (twoRuntimeValues)
                {
                    // Two runtime values: remove second LDA (value2), emit CMP $addr.
                    // A retains value1 from the preceding instruction.
                    RemoveLastInstructions(1);
                    Emit(Opcode.CMP, AddressMode.Absolute, cmpAbsOp.Address);
                    if (adjustValue != 0)
                        EmitStrictComparisonCarry();
                    _savedRuntimeToTemp = false;
                }
                else
                {
                    // Single runtime value + constant: keep the LDA, emit CMP #constant.
                    if (compareValue > 255 || compareValue < 0)
                        return false;
                    Emit(Opcode.CMP, AddressMode.Immediate, (byte)compareValue);
                }
                return true;
            }

            // Handle LDA ZeroPage (ImmediateOperand) — byte overload in Emit.
            // This occurs when the dup cascade handler reloads a value from TEMP.
            if (lastInstr.Opcode == Opcode.LDA
                && lastInstr.Mode == AddressMode.ZeroPage
                && lastInstr.Operand is ImmediateOperand)
            {
                // Single runtime value from zero page — keep the LDA, emit CMP #constant.
                if (compareValue > 255 || compareValue < 0)
                    return false;
                Emit(Opcode.CMP, AddressMode.Immediate, (byte)compareValue);
                return true;
            }
        }
        if (compareValue > 255 || compareValue < 0)
            return false;

        // Constant comparison: remove last LDA #imm, emit CMP #imm
        if (block.Count > 0)
        {
            var last = block[block.Count - 1];
            if (last.Opcode == Opcode.LDA && last.Mode == AddressMode.Immediate)
                RemoveLastInstructions(1);
        }
        Emit(Opcode.CMP, AddressMode.Immediate, (byte)compareValue);
        return true;
    }

    void EmitStrictComparisonCarry()
    {
        // CMP sets carry for >=. Clear it on equality to represent > without
        // incrementing the runtime right operand (which would wrap at 255).
        // Callers consume this adjusted carry with BCS/BCC; CMP's Z/N are unchanged.
        Emit(Opcode.BNE, AddressMode.Relative, 1);
        Emit(Opcode.CLC, AddressMode.Implied);
    }

    void RefreshByteResultFlags()
    {
        var block = CurrentBlock;
        if (block is null || block.Count == 0)
            return;

        var last = block[block.Count - 1];
        // These built-ins explicitly restore A with TXA after stack cleanup.
        if (last.Opcode == Opcode.JSR && last.Operand is LabelOperand label &&
            label.Label is nameof(rect_overlap) or nameof(sprite_overlap))
            return;
        if (last.Opcode is Opcode.JSR or Opcode.LDX or Opcode.LDY
            or Opcode.INX or Opcode.INY or Opcode.DEX or Opcode.DEY)
            Emit(Opcode.CMP, AddressMode.Immediate, 0);
    }

    /// <summary>
    /// Tries to emit a 16-bit comparison and branch sequence.
    /// When A:X hold a 16-bit runtime value (from a word local load), this method
    /// scans the emitted block to find the local's memory addresses and emits a
    /// multi-byte comparison against a compile-time constant.
    ///
    /// Returns true if the 16-bit comparison was emitted, false if the block doesn't
    /// contain a word local pattern (LDA/LDX Absolute pair) and the caller should
    /// fall through to the 8-bit comparison path.
    ///
    /// branchTaken: the branch opcode for the "taken" case (BCC for LT, BCS for GE, BEQ for EQ, BNE for NE).
    /// </summary>
    /// <summary>
    /// Emits a 16-bit comparison and branch sequence.
    /// When A:X hold a 16-bit value (_ushortInAX is true), compares against
    /// the constant cmpVal using CPX for hi byte and CMP for lo byte.
    /// The caller must verify _ushortInAX is true before calling.
    /// </summary>
    void EmitBranch16Bit(int cmpVal, string labelName, Opcode branchTaken, bool isShortForm)
    {
        byte cmpLo = (byte)(cmpVal & 0xFF);
        byte cmpHi = (byte)((cmpVal >> 8) & 0xFF);

        // A:X holds the 16-bit value (lo in A, hi in X).
        // Use CPX for hi byte comparison and CMP for lo byte.
        if (isShortForm)
            EmitBranch16DirectShort(cmpLo, cmpHi, labelName, branchTaken);
        else
            EmitBranch16DirectLong(cmpLo, cmpHi, labelName, branchTaken);

        _ushortInAX = false;
        _runtimeValueInA = false;
    }

    /// <summary>
    /// Emits a 16-bit comparison + short branch sequence (target reachable via relative branch).
    /// </summary>
    void EmitBranch16Short(ushort loAddr, ushort hiAddr, byte cmpLo, byte cmpHi, string labelName, Opcode branchTaken)
    {
        switch (branchTaken)
        {
            case Opcode.BNE:
                // hi differ → taken; else compare lo
                // LDA hi; CMP #hi; BNE target; LDA lo; CMP #lo; BNE target
                Emit(Opcode.LDA, AddressMode.Absolute, hiAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpHi);
                EmitWithLabel(Opcode.BNE, AddressMode.Relative, labelName);
                Emit(Opcode.LDA, AddressMode.Absolute, loAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                EmitWithLabel(Opcode.BNE, AddressMode.Relative, labelName);
                break;

            case Opcode.BEQ:
                // hi differ → skip; else compare lo → BEQ target
                // LDA hi; CMP #hi; BNE +7; LDA lo; CMP #lo; BEQ target
                // Skip: LDA(3) + CMP(2) + BEQ(2) = 7
                Emit(Opcode.LDA, AddressMode.Absolute, hiAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpHi);
                Emit(Opcode.BNE, AddressMode.Relative, 7);
                Emit(Opcode.LDA, AddressMode.Absolute, loAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                EmitWithLabel(Opcode.BEQ, AddressMode.Relative, labelName);
                break;

            case Opcode.BCC: // less than (unsigned)
                // hi < hi_c → taken; hi > hi_c → skip; else compare lo
                // LDA hi; CMP #hi; BCC target; BNE +7; LDA lo; CMP #lo; BCC target
                // Skip from BNE: LDA(3) + CMP(2) + BCC(2) = 7
                Emit(Opcode.LDA, AddressMode.Absolute, hiAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpHi);
                EmitWithLabel(Opcode.BCC, AddressMode.Relative, labelName);
                Emit(Opcode.BNE, AddressMode.Relative, 7);
                Emit(Opcode.LDA, AddressMode.Absolute, loAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                EmitWithLabel(Opcode.BCC, AddressMode.Relative, labelName);
                break;

            case Opcode.BCS: // greater or equal (unsigned)
                // hi < hi_c → skip; hi > hi_c → taken; else compare lo
                // LDA hi; CMP #hi; BCC +9; BNE target; LDA lo; CMP #lo; BCS target
                // Skip from BCC: BNE(2) + LDA(3) + CMP(2) + BCS(2) = 9
                Emit(Opcode.LDA, AddressMode.Absolute, hiAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpHi);
                Emit(Opcode.BCC, AddressMode.Relative, 9);
                EmitWithLabel(Opcode.BNE, AddressMode.Relative, labelName);
                Emit(Opcode.LDA, AddressMode.Absolute, loAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                EmitWithLabel(Opcode.BCS, AddressMode.Relative, labelName);
                break;
        }
    }

    /// <summary>
    /// Emits a 16-bit comparison + long branch sequence (target requires JMP trampoline).
    /// </summary>
    void EmitBranch16Long(ushort loAddr, ushort hiAddr, byte cmpLo, byte cmpHi, string labelName, Opcode branchTaken)
    {
        switch (branchTaken)
        {
            case Opcode.BNE:
                // LDA hi; CMP #hi; BEQ +3; JMP target; LDA lo; CMP #lo; BEQ +3; JMP target
                Emit(Opcode.LDA, AddressMode.Absolute, hiAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpHi);
                Emit(Opcode.BEQ, AddressMode.Relative, 3);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);
                Emit(Opcode.LDA, AddressMode.Absolute, loAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                Emit(Opcode.BEQ, AddressMode.Relative, 3);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);
                break;

            case Opcode.BEQ:
                // LDA hi; CMP #hi; BNE +10; LDA lo; CMP #lo; BNE +3; JMP target
                // Skip from first BNE: LDA(3) + CMP(2) + BNE(2) + JMP(3) = 10
                Emit(Opcode.LDA, AddressMode.Absolute, hiAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpHi);
                Emit(Opcode.BNE, AddressMode.Relative, 10);
                Emit(Opcode.LDA, AddressMode.Absolute, loAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                Emit(Opcode.BNE, AddressMode.Relative, 3);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);
                break;

            case Opcode.BCC: // less than
                // LDA hi; CMP #hi; BCS +3; JMP target; BNE +10; LDA lo; CMP #lo; BCS +3; JMP target
                // At BNE: skip LDA(3) + CMP(2) + BCS(2) + JMP(3) = 10
                Emit(Opcode.LDA, AddressMode.Absolute, hiAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpHi);
                Emit(Opcode.BCS, AddressMode.Relative, 3);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);
                Emit(Opcode.BNE, AddressMode.Relative, 10);
                Emit(Opcode.LDA, AddressMode.Absolute, loAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                Emit(Opcode.BCS, AddressMode.Relative, 3);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);
                break;

            case Opcode.BCS: // greater or equal
                // [0] LDA hi (3); [3] CMP #hi (2)
                // [5] BCC +15 (2) → skip to done at [22]
                // [7] BEQ +3 (2) → skip JMP, check lo at [12]
                // [9] JMP target (3) → hi > hi_c → taken
                // [12] LDA lo (3); [15] CMP #lo (2)
                // [17] BCC +3 (2) → skip to done at [22]
                // [19] JMP target (3) → lo >= lo_c → taken
                // [22] = done
                Emit(Opcode.LDA, AddressMode.Absolute, hiAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpHi);
                Emit(Opcode.BCC, AddressMode.Relative, 15);
                Emit(Opcode.BEQ, AddressMode.Relative, 3);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);
                Emit(Opcode.LDA, AddressMode.Absolute, loAddr);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                Emit(Opcode.BCC, AddressMode.Relative, 3);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);
                break;
        }
    }

    /// <summary>
    /// Emits a 16-bit comparison + short branch when A:X hold the value directly (e.g., from JSR return).
    /// Uses CPX for hi byte comparison (X register) and CMP for lo byte (A register).
    /// </summary>
    void EmitBranch16DirectShort(byte cmpLo, byte cmpHi, string labelName, Opcode branchTaken)
    {
        switch (branchTaken)
        {
            case Opcode.BNE:
                // CPX #hi; BNE target; CMP #lo; BNE target
                Emit(Opcode.CPX, AddressMode.Immediate, cmpHi);
                EmitWithLabel(Opcode.BNE, AddressMode.Relative, labelName);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                EmitWithLabel(Opcode.BNE, AddressMode.Relative, labelName);
                break;

            case Opcode.BEQ:
                // CPX #hi; BNE +4; CMP #lo; BEQ target
                // Skip: CMP(2) + BEQ(2) = 4
                Emit(Opcode.CPX, AddressMode.Immediate, cmpHi);
                Emit(Opcode.BNE, AddressMode.Relative, 4);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                EmitWithLabel(Opcode.BEQ, AddressMode.Relative, labelName);
                break;

            case Opcode.BCC: // less than (unsigned)
                // CPX #hi; BCC target; BNE +4; CMP #lo; BCC target
                // Skip from BNE: CMP(2) + BCC(2) = 4
                Emit(Opcode.CPX, AddressMode.Immediate, cmpHi);
                EmitWithLabel(Opcode.BCC, AddressMode.Relative, labelName);
                Emit(Opcode.BNE, AddressMode.Relative, 4);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                EmitWithLabel(Opcode.BCC, AddressMode.Relative, labelName);
                break;

            case Opcode.BCS: // greater or equal (unsigned)
                // CPX #hi; BCC +6; BNE target; CMP #lo; BCS target
                // Skip from BCC: BNE(2) + CMP(2) + BCS(2) = 6
                Emit(Opcode.CPX, AddressMode.Immediate, cmpHi);
                Emit(Opcode.BCC, AddressMode.Relative, 6);
                EmitWithLabel(Opcode.BNE, AddressMode.Relative, labelName);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                EmitWithLabel(Opcode.BCS, AddressMode.Relative, labelName);
                break;
        }
    }

    /// <summary>
    /// Emits a 16-bit comparison + long branch when A:X hold the value directly.
    /// Uses CPX for hi byte and CMP for lo byte, with JMP trampolines for far targets.
    /// </summary>
    void EmitBranch16DirectLong(byte cmpLo, byte cmpHi, string labelName, Opcode branchTaken)
    {
        switch (branchTaken)
        {
            case Opcode.BNE:
                // CPX #hi; BEQ +3; JMP target; CMP #lo; BEQ +3; JMP target
                Emit(Opcode.CPX, AddressMode.Immediate, cmpHi);
                Emit(Opcode.BEQ, AddressMode.Relative, 3);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                Emit(Opcode.BEQ, AddressMode.Relative, 3);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);
                break;

            case Opcode.BEQ:
                // CPX #hi; BNE +7; CMP #lo; BNE +3; JMP target
                // Skip from BNE: CMP(2) + BNE(2) + JMP(3) = 7
                Emit(Opcode.CPX, AddressMode.Immediate, cmpHi);
                Emit(Opcode.BNE, AddressMode.Relative, 7);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                Emit(Opcode.BNE, AddressMode.Relative, 3);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);
                break;

            case Opcode.BCC: // less than
                // CPX #hi; BCS +3; JMP target; BNE +7; CMP #lo; BCS +3; JMP target
                // At BNE: skip CMP(2) + BCS(2) + JMP(3) = 7
                Emit(Opcode.CPX, AddressMode.Immediate, cmpHi);
                Emit(Opcode.BCS, AddressMode.Relative, 3);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);
                Emit(Opcode.BNE, AddressMode.Relative, 7);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                Emit(Opcode.BCS, AddressMode.Relative, 3);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);
                break;

            case Opcode.BCS: // greater or equal
                // CPX #hi; BCC +12; BEQ +3; JMP target; CMP #lo; BCC +3; JMP target
                // Skip BCC: BEQ(2) + JMP(3) + CMP(2) + BCC(2) + JMP(3) = 12
                Emit(Opcode.CPX, AddressMode.Immediate, cmpHi);
                Emit(Opcode.BCC, AddressMode.Relative, 12);
                Emit(Opcode.BEQ, AddressMode.Relative, 3);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);
                Emit(Opcode.CMP, AddressMode.Immediate, cmpLo);
                Emit(Opcode.BCC, AddressMode.Relative, 3);
                EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);
                break;
        }
    }

    /// <summary>
    /// Emits an absolute JMP to the specified label.
    /// </summary>
    void EmitJMP(string labelName) => EmitWithLabel(Opcode.JMP, AddressMode.Absolute, labelName);

    /// <summary>
    /// Emits 6502 code to multiply A by a constant factor using shifts and adds.
    /// A must contain the value to multiply; result is left in A.
    /// </summary>
    void EmitMultiplyA(int factor)
    {
        if (factor == 1) return;
        if (factor == 2)
        {
            Emit(Opcode.ASL, AddressMode.Accumulator);
            return;
        }
        if (factor == 4)
        {
            Emit(Opcode.ASL, AddressMode.Accumulator);
            Emit(Opcode.ASL, AddressMode.Accumulator);
            return;
        }
        if (factor == 8)
        {
            Emit(Opcode.ASL, AddressMode.Accumulator);
            Emit(Opcode.ASL, AddressMode.Accumulator);
            Emit(Opcode.ASL, AddressMode.Accumulator);
            return;
        }
        // For non-power-of-2, use shift+add (e.g., *3 = *2 + *1, *6 = *2 * 3)
        // Store A in TEMP, use shifts and add back
        if ((factor & (factor - 1)) != 0)
        {
            // General case: decompose into shifts and adds
            // For small struct sizes (common: 2-8 bytes), this covers most cases
            Emit(Opcode.STA, AddressMode.ZeroPage, TEMP); // TEMP
            int remaining = factor;
            bool first = true;
            for (int bit = 0; remaining > 0; bit++)
            {
                if ((remaining & 1) != 0)
                {
                    if (first)
                    {
                        Emit(Opcode.LDA, AddressMode.ZeroPage, TEMP); // start with original
                        for (int s = 0; s < bit; s++)
                            Emit(Opcode.ASL, AddressMode.Accumulator);
                        first = false;
                    }
                    else
                    {
                        Emit(Opcode.STA, AddressMode.ZeroPage, TEMP_HI); // save partial to TEMP+1
                        Emit(Opcode.LDA, AddressMode.ZeroPage, TEMP);
                        for (int s = 0; s < bit; s++)
                            Emit(Opcode.ASL, AddressMode.Accumulator);
                        Emit(Opcode.CLC, AddressMode.Implied);
                        Emit(Opcode.ADC, AddressMode.ZeroPage, TEMP_HI);
                    }
                }
                remaining >>= 1;
            }
        }
        else
        {
            // Pure power of 2
            while (factor > 1)
            {
                Emit(Opcode.ASL, AddressMode.Accumulator);
                factor >>= 1;
            }
        }
    }

    /// <summary>
    /// Handles Add and Sub operations. For patterns like x++ or x--, emits optimized INC/DEC.
    /// For other arithmetic, performs compile-time calculation.
    /// </summary>
    // The rhs instruction index when the first Add/Sub operand is a verified
    // 16-bit result whose high byte is still live in X: the producer left it
    // in A:X, no branch intervenes, and the second operand was loaded by a
    // plain byte ldloc/ldarg (STA TEMP + LDA), which leaves X untouched.
    // Array loads (LDX index) and calls clobber X, so they don't qualify.
    // Returns -1 when the pattern doesn't hold.
    // The carry/borrow into X is also skipped when the result is immediately
    // truncated to a byte: conv.u1 keeps only A and discards X, so the
    // propagation would be dead code that still shifts sample ROMs.
    int VerifiedWordRhs()
    {
        if (_numericValues == null || Instructions == null || Index >= _numericValues.Inputs.Length
            || _numericValues.Inputs[Index].Length != 2)
            return -1;
        int lhs = _numericValues.Inputs[Index][0], rhs = _numericValues.Inputs[Index][1];
        if (lhs < 0 || rhs < 0)
            return -1;
        if (!_verifiedWordResults.Contains(lhs) || ILBranchTargets.HasEntryAfter(Instructions, lhs, Index))
            return -1;
        if (Index + 1 < Instructions.Length && Instructions[Index + 1].OpCode == ILOpCode.Conv_u1)
            return -1;
        return Instructions[rhs].GetLdlocIndex() is int
            || NumericArgIndex(Instructions[rhs]) is int ? rhs : -1;
    }

    void HandleAddSub(bool isAdd)
    {
        _lastStaticFieldAddress = null;
        int operand = Stack.Pop(); // The value being added/subtracted (e.g., 1)
        int baseValue = Stack.Pop(); // The base value (from local variable)

        if (!_ushortInAX &&
            Instructions is not null && Index >= 2 &&
            Instructions[Index - 1].OpCode == ILOpCode.Ldsfld &&
            Instructions[Index - 2].GetLdcValue() is >= 0 and <= byte.MaxValue &&
            CurrentBlock is { Count: >= 2 } fieldBlock &&
            fieldBlock[fieldBlock.Count - 1] is { Opcode: Opcode.LDA, Mode: AddressMode.Absolute, Operand: AbsoluteOperand fieldAddress } &&
            fieldBlock[fieldBlock.Count - 2] is { Opcode: Opcode.JSR, Operand: LabelOperand { Label: "pusha" } })
        {
            // The left constant is still in A before the field's push/load pair.
            RemoveLastInstructions(2);
            Emit(isAdd ? Opcode.CLC : Opcode.SEC, AddressMode.Implied);
            Emit(isAdd ? Opcode.ADC : Opcode.SBC, AddressMode.Absolute, fieldAddress.Address);
            _savedConstantViaPusha = false;
            _runtimeValueInA = true;
            _lastLoadedLocalIndex = null;
            Stack.Push(0);
            return;
        }

        // Check if this is an x++ or x-- pattern:
        // Ldloc_N, Ldc_i4_1, Add/Sub, Conv_u1, Stloc_N (where the two N's match)
        if (_lastLoadedLocalIndex.HasValue && operand == 1 && 
            Locals.TryGetValue(_lastLoadedLocalIndex.Value, out var loadedLocal) && loadedLocal.Address.HasValue &&
            Instructions is not null && Index >= 2 && Index + 2 < Instructions.Length &&
            Instructions[Index - 1].GetLdcValue() == 1 &&
            Instructions[Index - 2].GetLdlocIndex() == _lastLoadedLocalIndex)
        {
            var next1 = Instructions[Index + 1];
            var next2 = Instructions[Index + 2];
            
            int? storeLocalIndex = next2.GetStlocIndex();
            
            if ((next1.OpCode == ILOpCode.Conv_u1 || next1.OpCode == ILOpCode.Conv_u2 ||
                 next1.OpCode == ILOpCode.Conv_u4 || next1.OpCode == ILOpCode.Conv_u8) &&
                storeLocalIndex == _lastLoadedLocalIndex)
            {
                // This is an x++ or x-- pattern!
                ushort addr = (ushort)loadedLocal.Address.Value;

                if (loadedLocal.IsWord)
                {
                    // When _ushortInAX is true, WriteLdc returned early (no pushax/LDA emitted)
                    // so only LDA $lo + LDX $hi (2 instructions) need removal.
                    // When false, pushax was emitted: LDA $lo + LDX $hi + JSR pushax + LDA #1 (4).
                    RemoveLastInstructions(_ushortInAX ? 2 : 4);
                    if (isAdd)
                    {
                        // INC lo; BNE +3; INC hi
                        Emit(Opcode.INC, AddressMode.Absolute, addr);
                        Emit(Opcode.BNE, AddressMode.Relative, 0x03);
                        Emit(Opcode.INC, AddressMode.Absolute, (ushort)(addr + 1));
                    }
                    else
                    {
                        // LDA lo; BNE +3; DEC hi; DEC lo
                        Emit(Opcode.LDA, AddressMode.Absolute, addr);
                        Emit(Opcode.BNE, AddressMode.Relative, 0x03);
                        Emit(Opcode.DEC, AddressMode.Absolute, (ushort)(addr + 1));
                        Emit(Opcode.DEC, AddressMode.Absolute, addr);
                    }
                }
                else
                {
                    // 8-bit local: remove LDA $addr + LDA #1 (2 instructions)
                    RemoveLastInstructions(2);
                    if (isAdd)
                    {
                        Emit(Opcode.INC, AddressMode.Absolute, addr);
                    }
                    else
                    {
                        Emit(Opcode.DEC, AddressMode.Absolute, addr);
                    }
                }
                
                // Signal that Stloc should be skipped
                _pendingIncDecLocal = _lastLoadedLocalIndex;
                
                // The removal may have deleted a STA $TEMP emitted by WriteLdloc's
                // _runtimeValueInA save. Clear stale state flags so downstream handlers
                // don't reference a non-existent TEMP save or skip needed LDA emissions.
                _savedRuntimeToTemp = false;
                _runtimeValueInA = false;

                // Push the updated value (for tracking)
                int result = isAdd ? baseValue + 1 : baseValue - 1;
                Stack.Push(result);
                _lastLoadedLocalIndex = null;
                return;
            }
        }
        
        // 16-bit arithmetic: two runtime ushort values
        // First ushort saved to TEMP (lo) + TEMP2 (hi), second in A:X
        if (_savedUshortToTemp && _ushortInAX)
        {
            if (isAdd)
            {
                // Addition is commutative: A:X + TEMP:TEMP2
                Emit(Opcode.CLC, AddressMode.Implied);
                Emit(Opcode.ADC, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                Emit(Opcode.STA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                Emit(Opcode.TXA, AddressMode.Implied);
                Emit(Opcode.ADC, AddressMode.ZeroPage, (byte)NESConstants.TEMP2);
                Emit(Opcode.TAX, AddressMode.Implied);
                Emit(Opcode.LDA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
            }
            else
            {
                // Subtraction: TEMP:TEMP2 - A:X (first - second)
                // Save second operand (A:X), then load first and subtract
                Emit(Opcode.STA, AddressMode.ZeroPage, (byte)NESConstants.TEMP3);
                Emit(Opcode.LDA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                Emit(Opcode.SEC, AddressMode.Implied);
                Emit(Opcode.SBC, AddressMode.ZeroPage, (byte)NESConstants.TEMP3);
                Emit(Opcode.STA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                Emit(Opcode.STX, AddressMode.ZeroPage, (byte)NESConstants.TEMP3);
                Emit(Opcode.LDA, AddressMode.ZeroPage, (byte)NESConstants.TEMP2);
                Emit(Opcode.SBC, AddressMode.ZeroPage, (byte)NESConstants.TEMP3);
                Emit(Opcode.TAX, AddressMode.Implied);
                Emit(Opcode.LDA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
            }
            Stack.Push(0);
            _lastLoadedLocalIndex = null;
            _savedUshortToTemp = false;
            _runtimeValueInA = true;
            // Result is in A:X (16-bit)
            return;
        }

        // 16-bit arithmetic: ushort +/- constant
        if (_ushortInAX)
        {
            // Byte literal loads can track a negative IL constant as its low byte only.
            if (Instructions != null && Index > 0 && Instructions[Index - 1].GetLdcValue() is < 0 and int signedLiteral)
                operand = signedLiteral;
            byte lo = (byte)(operand & 0xFF);
            byte hi = (byte)((operand >> 8) & 0xFF);
            if (isAdd)
            {
                Emit(Opcode.CLC, AddressMode.Implied);
                Emit(Opcode.ADC, AddressMode.Immediate, lo);
                if (hi != 0)
                {
                    // Full 16-bit add: also add hi byte to X via TEMP
                    Emit(Opcode.STA, AddressMode.ZeroPage, TEMP);
                    Emit(Opcode.TXA, AddressMode.Implied);
                    Emit(Opcode.ADC, AddressMode.Immediate, hi);
                    Emit(Opcode.TAX, AddressMode.Implied);
                    Emit(Opcode.LDA, AddressMode.ZeroPage, TEMP);
                }
                else
                {
                    Emit(Opcode.BCC, AddressMode.Relative, 1);
                    Emit(Opcode.INX, AddressMode.Implied);
                }
            }
            else
            {
                Emit(Opcode.SEC, AddressMode.Implied);
                Emit(Opcode.SBC, AddressMode.Immediate, lo);
                if (hi != 0)
                {
                    Emit(Opcode.STA, AddressMode.ZeroPage, TEMP);
                    Emit(Opcode.TXA, AddressMode.Implied);
                    Emit(Opcode.SBC, AddressMode.Immediate, hi);
                    Emit(Opcode.TAX, AddressMode.Implied);
                    Emit(Opcode.LDA, AddressMode.ZeroPage, TEMP);
                }
                else
                {
                    Emit(Opcode.BCS, AddressMode.Relative, 1);
                    Emit(Opcode.DEX, AddressMode.Implied);
                }
            }
            Stack.Push(0);
            _lastLoadedLocalIndex = null;
            _runtimeValueInA = true;
            return;
        }

        // Byte in A + ushort constant: A has byte, operand > 255
        // Produces 16-bit result in A:X
        if (operand > byte.MaxValue && (LastLDA || _runtimeValueInA || (_lastLoadedLocalIndex.HasValue &&
            Locals.TryGetValue(_lastLoadedLocalIndex.Value, out var localForUshort) && localForUshort.Address.HasValue)))
        {
            byte lo = (byte)(operand & 0xFF);
            byte hi = (byte)((operand >> 8) & 0xFF);
            if (isAdd)
            {
                Emit(Opcode.CLC, AddressMode.Implied);
                Emit(Opcode.ADC, AddressMode.Immediate, lo);
                Emit(Opcode.LDX, AddressMode.Immediate, hi);
                Emit(Opcode.BCC, AddressMode.Relative, 1);
                Emit(Opcode.INX, AddressMode.Implied);
            }
            else
            {
                Emit(Opcode.SEC, AddressMode.Implied);
                Emit(Opcode.SBC, AddressMode.Immediate, lo);
                Emit(Opcode.LDX, AddressMode.Immediate, hi);
                Emit(Opcode.BCS, AddressMode.Relative, 1);
                Emit(Opcode.DEX, AddressMode.Implied);
            }
            _ushortInAX = true;
            Stack.Push(0);
            _lastLoadedLocalIndex = null;
            _runtimeValueInA = true;
            return;
        }

        // Check if the value came from a local variable load (runtime value)
        // Same class of bug as AND: ldloc emits LDA $addr but doesn't set _runtimeValueInA
        Local? lastLocal = null;
        bool localInA = _lastLoadedLocalIndex.HasValue &&
            Locals.TryGetValue(_lastLoadedLocalIndex.Value, out lastLocal) && lastLocal.Address.HasValue;

        // Default: if we have runtime values, emit actual arithmetic
        if (_runtimeValueInA || localInA)
        {
            // Detect whether the local was loaded SECOND (ldc then ldloc pattern)
            // In that case, after removing 2 instructions, A has the constant,
            // and we need to use the local's address for arithmetic (not its compile-time value)
            bool useLocalAddress = false;
            ushort localAddr = 0;
            if (localInA && !_runtimeValueInA)
            {
                var block = CurrentBlock!;
                var lastInstr = block[block.Count - 1];
                useLocalAddress = lastInstr.Mode == AddressMode.Absolute && lastInstr.Opcode == Opcode.LDA;
                if (useLocalAddress)
                {
                    localAddr = (ushort)lastLocal!.Address!.Value;
                    // Remove pusha + ldloc's LDA — A retains constant from ldc
                    RemoveLastInstructions(2);
                    _savedConstantViaPusha = false; // pusha was removed from code
                }
                else
                {
                    // Local was loaded FIRST (ldloc then ldc). Only remove ldc's LDA.
                    // A retains local's value from ldloc's LDA which stays in the block.
                    RemoveLastInstructions(1);
                }
            }
            if (isAdd)
            {
                if (_savedRuntimeToTemp)
                {
                    // Two runtime values: first in TEMP, second in A
                    int verifiedRhs = VerifiedWordRhs();
                    if (verifiedRhs >= 0 && NumericType(verifiedRhs) == PrimitiveTypeCode.SByte)
                    {
                        // Signed-byte addend: its 16-bit form is 0x00xx or 0xFFxx,
                        // so the carry alone is not enough — propagate the sign
                        // byte into X too. BIT reads the saved addend's sign
                        // without disturbing the carry from the low add.
                        Emit(Opcode.STA, AddressMode.ZeroPage, (byte)NESConstants.TEMP2);
                        Emit(Opcode.CLC, AddressMode.Implied);
                        Emit(Opcode.ADC, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                        Emit(Opcode.STA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                        Emit(Opcode.LDA, AddressMode.Immediate, 0);
                        Emit(Opcode.BIT, AddressMode.ZeroPage, (byte)NESConstants.TEMP2);
                        Emit(Opcode.BPL, AddressMode.Relative, 2);
                        Emit(Opcode.LDA, AddressMode.Immediate, 0xFF);
                        Emit(Opcode.STA, AddressMode.ZeroPage, (byte)NESConstants.TEMP3);
                        Emit(Opcode.TXA, AddressMode.Implied);
                        Emit(Opcode.ADC, AddressMode.ZeroPage, (byte)NESConstants.TEMP3);
                        Emit(Opcode.TAX, AddressMode.Implied);
                        Emit(Opcode.LDA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                        _ushortInAX = true;
                        _verifiedWordResults.Add(Index);
                    }
                    else
                    {
                        Emit(Opcode.CLC, AddressMode.Implied);
                        Emit(Opcode.ADC, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                        if (verifiedRhs >= 0)
                        {
                            // The first operand is a 16-bit value whose high byte is still
                            // live in X (only its low byte was saved to TEMP when the second
                            // operand was loaded). Propagate the carry into X so the result
                            // stays a full 16-bit value in A:X instead of being truncated.
                            Emit(Opcode.BCC, AddressMode.Relative, 1);
                            Emit(Opcode.INX, AddressMode.Implied);
                            _ushortInAX = true;
                            _verifiedWordResults.Add(Index);
                        }
                    }
                }
                else if (_savedConstantViaPusha && (operand == 0 || _runtimeValueInA))
                {
                    // Constant was pusha'd, runtime in A — A + constant (commutative)
                    // Applies when operand==0 (no real Stack value for the add) or when
                    // _runtimeValueInA is true (a multiply result is in A and the pusha'd
                    // value is the constant from an earlier ldc, e.g. 4 + col * 6).
                    Emit(Opcode.STA, AddressMode.ZeroPage, (byte)NESConstants.TEMP2);
                    EmitJSR("popa");
                    Emit(Opcode.CLC, AddressMode.Implied);
                    Emit(Opcode.ADC, AddressMode.ZeroPage, (byte)NESConstants.TEMP2);
                    _savedConstantViaPusha = false;
                }
                else if (useLocalAddress)
                {
                    // constant + runtime_local: A = constant, add local's runtime value
                    Emit(Opcode.CLC, AddressMode.Implied);
                    Emit(Opcode.ADC, AddressMode.Absolute, localAddr);
                }
                else
                {
                    // Runtime value in A + compile-time constant
                    // When A holds a multiply result (previous==Mul) and the constant was
                    // the first operand (ldc before ldloc;ldc;mul), baseValue has the constant.
                    int addConst = (_runtimeValueInA && previous == ILOpCode.Mul) ? baseValue : operand;
                    Emit(Opcode.CLC, AddressMode.Implied);
                    Emit(Opcode.ADC, AddressMode.Immediate, checked((byte)addConst));
                }
            }
            else
            {
                if (_savedRuntimeToTemp)
                {
                    // Two runtime values: first in TEMP, second in A — need TEMP - A
                    // Swap: save A, load TEMP, subtract saved value
                    Emit(Opcode.STA, AddressMode.ZeroPage, (byte)(NESConstants.TEMP + 1));
                    Emit(Opcode.LDA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                    Emit(Opcode.SEC, AddressMode.Implied);
                    Emit(Opcode.SBC, AddressMode.ZeroPage, (byte)(NESConstants.TEMP + 1));
                    int verifiedRhs = VerifiedWordRhs();
                    if (verifiedRhs >= 0 && NumericType(verifiedRhs) == PrimitiveTypeCode.SByte)
                    {
                        // Signed-byte subtrahend: its 16-bit form is 0x00xx or
                        // 0xFFxx, so the borrow alone is not enough — propagate
                        // the sign byte into X too. The subtrahend is still
                        // saved in TEMP+1; BIT reads its sign without
                        // disturbing the carry from the low subtract.
                        Emit(Opcode.STA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                        Emit(Opcode.LDA, AddressMode.Immediate, 0);
                        Emit(Opcode.BIT, AddressMode.ZeroPage, (byte)(NESConstants.TEMP + 1));
                        Emit(Opcode.BPL, AddressMode.Relative, 2);
                        Emit(Opcode.LDA, AddressMode.Immediate, 0xFF);
                        Emit(Opcode.STA, AddressMode.ZeroPage, (byte)NESConstants.TEMP3);
                        Emit(Opcode.TXA, AddressMode.Implied);
                        Emit(Opcode.SBC, AddressMode.ZeroPage, (byte)NESConstants.TEMP3);
                        Emit(Opcode.TAX, AddressMode.Implied);
                        Emit(Opcode.LDA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                        _ushortInAX = true;
                        _verifiedWordResults.Add(Index);
                    }
                    else if (verifiedRhs >= 0)
                    {
                        // The first operand is a 16-bit value whose high byte is still
                        // live in X. Propagate the borrow from the low-byte subtract
                        // into X so the result stays a full 16-bit value in A:X.
                        Emit(Opcode.STA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                        Emit(Opcode.TXA, AddressMode.Implied);
                        Emit(Opcode.SBC, AddressMode.Immediate, 0);
                        Emit(Opcode.TAX, AddressMode.Implied);
                        Emit(Opcode.LDA, AddressMode.ZeroPage, (byte)NESConstants.TEMP);
                        _ushortInAX = true;
                        _verifiedWordResults.Add(Index);
                    }
                }
                else if (_savedConstantViaPusha && (operand == 0 || _runtimeValueInA))
                {
                    // Constant was pusha'd, runtime in A — need constant - A
                    // Applies when operand==0 (no real Stack value for the sub) or when
                    // _runtimeValueInA is true (a multiply result is in A).
                    Emit(Opcode.STA, AddressMode.ZeroPage, (byte)NESConstants.TEMP2);
                    EmitJSR("popa");
                    Emit(Opcode.SEC, AddressMode.Implied);
                    Emit(Opcode.SBC, AddressMode.ZeroPage, (byte)NESConstants.TEMP2);
                    _savedConstantViaPusha = false;
                }
                else if (useLocalAddress)
                {
                    // constant - runtime_local: A = constant, subtract local's runtime value
                    Emit(Opcode.SEC, AddressMode.Implied);
                    Emit(Opcode.SBC, AddressMode.Absolute, localAddr);
                }
                else
                {
                    // Runtime value in A - compile-time constant
                    // When A holds a multiply result (previous==Mul) and the constant was
                    // the first operand (ldc before ldloc;ldc;mul), baseValue has the constant.
                    int subConst = (_runtimeValueInA && previous == ILOpCode.Mul) ? baseValue : operand;
                    Emit(Opcode.SEC, AddressMode.Implied);
                    Emit(Opcode.SBC, AddressMode.Immediate, checked((byte)subConst));
                }
            }
            Stack.Push(0); // Placeholder
            _lastLoadedLocalIndex = null;
            _savedRuntimeToTemp = false;
            _savedConstantViaPusha = false;
            _runtimeValueInA = true; // Result of arithmetic is a runtime value
            return;
        }

        // Default: compile-time calculation only
        int compileTimeResult = isAdd ? baseValue + operand : baseValue - operand;
        Stack.Push(compileTimeResult);
        _lastLoadedLocalIndex = null;
    }

    /// <summary>
    /// Emits a 16-bit bitwise operation (AND/ORA/EOR) on A:X with an immediate mask.
    /// A holds the low byte, X holds the high byte. The operation is applied to both bytes.
    /// </summary>
    void Emit16BitBitwiseOp(Opcode opcode, int mask)
    {
        byte lo = (byte)(mask & 0xFF);
        byte hi = (byte)((mask >> 8) & 0xFF);

        // Determine if the operation on each byte is a no-op
        bool loIsNoop = (opcode == Opcode.AND && lo == 0xFF)
                     || (opcode != Opcode.AND && lo == 0x00);
        bool hiIsNoop = (opcode == Opcode.AND && hi == 0xFF)
                     || (opcode != Opcode.AND && hi == 0x00);

        // Apply operation to low byte (A) if not a no-op
        if (!loIsNoop)
            Emit(opcode, AddressMode.Immediate, lo);

        // Apply operation to high byte (X) if not a no-op
        if (!hiIsNoop)
        {
            Emit(Opcode.STA, AddressMode.ZeroPage, TEMP);
            Emit(Opcode.TXA, AddressMode.Implied);
            Emit(opcode, AddressMode.Immediate, hi);
            Emit(Opcode.TAX, AddressMode.Implied);
            Emit(Opcode.LDA, AddressMode.ZeroPage, TEMP);
        }
    }
}
