using System.Reflection.Metadata;
using dotnes.ObjectModel;

namespace dotnes;

/// <summary>
/// Local frame allocation — detects word locals, estimates method stack frame sizes,
/// computes non-overlapping frame offsets for the user method call graph, and
/// pre-allocates shared static field addresses.
/// </summary>
partial class Transpiler
{
    Dictionary<int, PrimitiveTypeCode> GetCompactIntLocalsForMethod(ILInstruction[] instructions,
        ReflectionCache reflection, string method, bool validateOperations = true,
        TryFinallyRegion[]? finallyRegions = null)
    {
        if (!NumericTypes.TryGetValue(method, out var types))
            return new();
        var ranges = new NumericRangeAnalysis(instructions, types, NumericTypes, reflection,
            GetNumericFieldTypes(), _closureNumericFieldTypes, finallyRegions);
        var compact = ranges.GetCompactIntLocals(method);
        if (validateOperations)
            ranges.ValidatePromotedArithmetic(method);
        return compact;
    }

    /// <summary>
    /// Pre-scan IL instructions for conv.u2 + stloc patterns to detect ushort locals.
    /// </summary>
    HashSet<int> DetectWordLocals(ILInstruction[] instructions, ReflectionCache? reflectionCache = null,
        string methodName = "main", TryFinallyRegion[]? finallyRegions = null)
    {
        var result = new HashSet<int>();
        if (NumericTypes.TryGetValue(methodName, out var types))
        {
            var compactInts = GetCompactIntLocalsForMethod(instructions, reflectionCache ?? new ReflectionCache(), methodName,
                validateOperations: false, finallyRegions: finallyRegions);
            foreach (var entry in compactInts)
                if (entry.Value is PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.Int16)
                    result.Add(entry.Key);
            for (int i = 0; i < types.Locals.Length; i++)
                if (types.Locals[i] is PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.Int16)
                {
                    // Only unsigned words can reuse byte storage without changing load signedness.
                    bool byteOnly = types.Locals[i] == PrimitiveTypeCode.UInt16;
                    for (int j = 0; j < instructions.Length; j++)
                        if (instructions[j].GetStlocIndex() == i
                            && (j == 0 || instructions[j - 1].OpCode != ILOpCode.Conv_u1)
                            || instructions[j].OpCode is ILOpCode.Ldloca or ILOpCode.Ldloca_s
                                && instructions[j].Integer == i)
                            byteOnly = false;
                    if (!byteOnly)
                        result.Add(i);
                }
        }
        for (int i = 0; i < instructions.Length - 1; i++)
        {
            bool isConvU2 = instructions[i].OpCode is ILOpCode.Conv_u2 or ILOpCode.Conv_i2;
            bool is16BitCall = instructions[i].OpCode == ILOpCode.Call
                && instructions[i].String is not null
                && reflectionCache is not null
                && reflectionCache.TryReturns16Bit(instructions[i].String!);

            if (!isConvU2 && !is16BitCall)
                continue;

            var next = instructions[i + 1];
            int? idx = next.GetStlocIndex();
            if (idx.HasValue)
                result.Add(idx.Value);
        }
        return result;
    }

    /// <summary>
    /// Pre-scan IL to estimate the number of local variable bytes a method will allocate.
    /// Simulates the transpiler's allocation rules: stloc targets (byte/word), newarr byte[]/struct[]
    /// arrays (whether stored to locals or consumed on eval stack), struct locals accessed via
    /// ldfld/stfld, and pad_poll temporaries.
    /// </summary>
    static int EstimateMethodLocalBytes(
        ILInstruction[] instructions,
        HashSet<int> wordLocals,
        Dictionary<string, List<(string Name, int Size)>>? structLayouts,
        int closureStructLocalIndex = -1,
        Dictionary<string, int>? closureFieldTypes = null,
        ISet<int>? fixedArrayOffsets = null,
        ArrayStorageAnalysis? arrayStorage = null)
    {
        int totalBytes = 0;

        // Track which stloc targets are newarr destinations (to avoid double-counting)
        var newarrStlocTargets = new HashSet<int>();

        // Pass 1: Count newarr allocations (both stloc and eval-stack patterns).
        // Every newarr consumes LocalCount bytes regardless of whether it's stored to a local.
        for (int i = 0; i < instructions.Length; i++)
        {
            if (instructions[i].OpCode != ILOpCode.Newarr)
                continue;

            // Look back for ldc to get array size
            int? count = i > 0 ? instructions[i - 1].GetLdcValue() : null;
            if (!count.HasValue || count.Value <= 0)
                continue;

            string? elementType = instructions[i].String;
            if (structLayouts is not null && elementType is not null
                && structLayouts.TryGetValue(elementType, out var fields))
            {
                int structSize = 0;
                foreach (var f in fields) structSize += f.Size;
                totalBytes += count.Value * structSize;
            }
            else if (fixedArrayOffsets?.Contains(instructions[i].Offset) != true)
            {
                totalBytes += count.Value; // byte/primitive array
            }

            // Check if this newarr flows into a stloc (skip dup in between)
            for (int j = i + 1; j < instructions.Length && j <= i + 3; j++)
            {
                if (instructions[j].OpCode == ILOpCode.Dup)
                    continue;
                int? stlocIdx = instructions[j].GetStlocIndex();
                if (stlocIdx.HasValue)
                    newarrStlocTargets.Add(stlocIdx.Value);
                break;
            }
        }

        // Array identity locals bind aliases in the writer, not scalar RAM slots.
        // Pass 2: Count scalar stloc targets (excluding newarr destinations)
        var countedLocals = new HashSet<int>();
        for (int i = 0; i < instructions.Length; i++)
        {
            int? stlocIdx = instructions[i].GetStlocIndex();
            if (stlocIdx.HasValue
                && !countedLocals.Contains(stlocIdx.Value)
                && !newarrStlocTargets.Contains(stlocIdx.Value)
                && arrayStorage?.GetInputStorage(instructions, i, 0)
                    is not (ArrayStorage.Ram or ArrayStorage.Rom or ArrayStorage.Parameter))
            {
                countedLocals.Add(stlocIdx.Value);
                totalBytes += wordLocals.Contains(stlocIdx.Value) ? 2 : 1;
            }
        }

        // Pass 3: Count struct locals accessed via ldloca → stfld/ldfld
        // (These are allocated on first field access, not via stloc)
        if (structLayouts is not null)
        {
            var structLocalsCounted = new HashSet<int>();
            for (int i = 0; i < instructions.Length; i++)
            {
                if (instructions[i].OpCode is ILOpCode.Ldloca_s or ILOpCode.Ldloca
                    && instructions[i].Integer is int ldlocaIdx
                    && !countedLocals.Contains(ldlocaIdx)
                    && !newarrStlocTargets.Contains(ldlocaIdx)
                    && !structLocalsCounted.Contains(ldlocaIdx))
                {
                    // Skip closure struct local — its fields are allocated separately
                    if (ldlocaIdx == closureStructLocalIndex)
                        continue;

                    for (int j = i + 1; j < instructions.Length && j <= i + 3; j++)
                    {
                        if (instructions[j].OpCode is ILOpCode.Stfld or ILOpCode.Ldfld
                            && instructions[j].String is string fieldName)
                        {
                            // Skip closure fields — they are pre-allocated
                            if (closureFieldTypes != null && closureFieldTypes.ContainsKey(fieldName))
                                break;

                            int structSize = FindStructSizeByField(fieldName, structLayouts);
                            if (structSize > 0)
                            {
                                totalBytes += structSize;
                                structLocalsCounted.Add(ldlocaIdx);
                            }
                            break;
                        }
                    }
                }
            }
        }

        // Pass 4: pad_poll allocates 1 temp byte on first call
        for (int i = 0; i < instructions.Length; i++)
        {
            if (instructions[i].OpCode == ILOpCode.Call && instructions[i].String == "pad_poll")
            {
                totalBytes += 1;
                break; // only 1 temp regardless of how many calls
            }
        }

        return totalBytes;
    }

    /// <summary>
    /// Compute frame offsets for each user method based on the call graph.
    /// Methods called by other user methods get offsets that avoid overlapping
    /// with their callers' locals. Methods not in any call chain use the base offset.
    /// </summary>
    Dictionary<string, int> ComputeMethodFrameOffsets(
        Dictionary<string, ILInstruction[]> userMethods,
        ReflectionCache? reflectionCache,
        int baseOffset,
        Dictionary<string, List<(string Name, int Size)>>? structLayouts,
        int closureStructLocalIndex = -1,
        Dictionary<string, int>? closureFieldTypes = null,
        IReadOnlyDictionary<string, HashSet<int>>? fixedArrayOffsets = null,
        ArrayStorageAnalysis? arrayStorage = null)
    {
        // Step 1: Estimate local byte counts for each method
        var localByteCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kvp in userMethods)
        {
            var wordLocals = DetectWordLocals(kvp.Value, reflectionCache, kvp.Key,
                UserMethodExceptionRegions.TryGetValue(kvp.Key, out var regions) ? regions : null);
            localByteCounts[kvp.Key] = EstimateMethodLocalBytes(kvp.Value, wordLocals, structLayouts,
                closureStructLocalIndex, closureFieldTypes,
                fixedArrayOffsets != null && fixedArrayOffsets.TryGetValue(kvp.Key, out var reservedOffsets) ? reservedOffsets : null,
                arrayStorage);
        }

        // Step 2: Build call graph — which user methods does each method call?
        var callGraph = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var kvp in userMethods)
        {
            var callees = new HashSet<string>(StringComparer.Ordinal);
            foreach (var inst in kvp.Value)
            {
                if (inst.OpCode == ILOpCode.Call && inst.String is not null
                    && userMethods.ContainsKey(inst.String))
                {
                    callees.Add(inst.String);
                }
            }
            callGraph[kvp.Key] = callees;
        }

        // Step 3: Fixed-point iteration to propagate offsets along call edges
        // For edge caller → callee: callee.offset >= caller.offset + caller.localBytes
        var offsets = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var method in userMethods.Keys)
            offsets[method] = baseOffset;

        bool changed = true;
        int maxIterations = userMethods.Count + 1; // sufficient for acyclic graphs
        int iteration = 0;
        while (changed && iteration < maxIterations)
        {
            iteration++;
            changed = false;
            foreach (var kvp in callGraph)
            {
                int callerEnd = offsets[kvp.Key] + localByteCounts[kvp.Key];
                foreach (var callee in kvp.Value)
                {
                    if (callerEnd > offsets[callee])
                    {
                        offsets[callee] = callerEnd;
                        changed = true;
                    }
                }
            }
        }

        // If we exhausted iterations and still haven't converged, the call graph
        // has cycles (mutual/self recursion). Fail fast rather than silently
        // returning incorrect overlapping offsets.
        if (changed)
            throw new InvalidOperationException(
                "Recursive call cycle detected among user methods. " +
                "NES programs do not support recursion due to limited stack space.");

        return offsets;
    }

    /// <summary>
    /// Pre-scans main and all user method IL for user-defined static field references
    /// (Stsfld/Ldsfld) and allocates a shared address for each unique field.
    /// This ensures all methods resolve the same field name to the same RAM address.
    /// Multi-byte fields (ushort, short) get 2 bytes of RAM.
    /// </summary>
    (Dictionary<string, ushort> addresses, HashSet<string> wordFields, int totalBytes, Dictionary<string, (ushort Address, int ArraySize)> arrayFields) PreAllocateStaticFields(ILInstruction[] mainInstructions)
    {
        var fieldNames = new HashSet<string>(StringComparer.Ordinal);

        // Scan main IL
        foreach (var instr in mainInstructions)
        {
            if (instr.OpCode is ILOpCode.Stsfld or ILOpCode.Ldsfld && instr.String is not null)
                fieldNames.Add(instr.String);
        }

        // Scan user method IL
        foreach (var kvp in UserMethods)
        {
            foreach (var instr in kvp.Value)
            {
                if (instr.OpCode is ILOpCode.Stsfld or ILOpCode.Ldsfld && instr.String is not null)
                    fieldNames.Add(instr.String);
            }
        }

        // Remove NESLib fields that are handled specially
        fieldNames.Remove("oam_off");

        // Build field size map from metadata
        var fieldSizes = BuildStaticFieldSizes();
        var ambiguousFields = new HashSet<string>(StringComparer.Ordinal);
        var fieldTypes = GetNumericFieldTypes(ambiguousFields);

        // Allocate addresses sequentially starting at LocalStackBase,
        // using the correct byte size for each field.
        var addresses = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var wordFields = new HashSet<string>(StringComparer.Ordinal);
        var arrayFields = new Dictionary<string, (ushort Address, int ArraySize)>(StringComparer.Ordinal);
        int offset = 0;
        foreach (var name in fieldNames.OrderBy(n => n, StringComparer.Ordinal))
        {
            if (ambiguousFields.Contains(name))
                throw new TranspileException(
                    $"Static field '{name}' has conflicting declared types in this assembly. " +
                    "Rename the same-named fields so the NES backend can determine their storage width unambiguously.");
            if (fieldTypes.TryGetValue(name, out var type)
                && type is not (null or PrimitiveTypeCode.Boolean or PrimitiveTypeCode.Byte
                    or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16))
                throw new TranspileException(
                    $"Static field '{name}' has unsupported primitive type {type}. " +
                    "Use an explicitly supported storage type (byte, sbyte, short or ushort) with conversions " +
                    "only when its range and truncation semantics are intended. Compact Int32 proofs apply to locals only.");
            addresses[name] = (ushort)(NESConstants.LocalStackBase + offset);
            int size = fieldSizes.TryGetValue(name, out var s) ? s : 1;
            if (size < 0)
            {
                // Array field: negative size encodes array byte count
                int arraySize = -size;
                arrayFields[name] = ((ushort)(NESConstants.LocalStackBase + offset), arraySize);
                offset += arraySize;
                _logger.WriteLine($"Static field '{name}' allocated at ${addresses[name]:X4} (byte[{arraySize}])");
            }
            else
            {
                if (size > 1)
                    wordFields.Add(name);
                offset += size;
                _logger.WriteLine($"Static field '{name}' allocated at ${addresses[name]:X4} ({size} byte{(size > 1 ? "s" : "")})");
            }
            if (offset > NESConstants.MaxLocalBytes)
                throw new TranspileException(
                    $"Static fields require {offset} bytes but only {NESConstants.MaxLocalBytes} bytes are available " +
                    $"in NES RAM (${NESConstants.LocalStackBase:X4}–$07FF). Reduce the number or size of static fields.");
        }
        return (addresses, wordFields, offset, arrayFields);
    }
}
