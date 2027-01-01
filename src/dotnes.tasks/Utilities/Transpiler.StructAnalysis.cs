using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using dotnes.ObjectModel;

namespace dotnes;

/// <summary>
/// Struct analysis — detects struct layouts, decodes field sizes, and builds static field
/// size maps.
/// </summary>
partial class Transpiler
{
    readonly Dictionary<string, PrimitiveTypeCode?> _closureNumericFieldTypes = new(StringComparer.Ordinal);
    readonly Dictionary<string, MethodDefinition> _userMethodDefinitions = new(StringComparer.Ordinal);
    readonly HashSet<TypeDefinitionHandle> _closureTypes = new();

    /// <summary>
    /// Scans the assembly's TypeDefinitions for user-defined value types (structs)
    /// and returns a dictionary of struct name → field list (name, size in bytes).
    /// </summary>
    Dictionary<string, List<(string Name, int Size)>> DetectStructLayouts()
    {
        var result = new Dictionary<string, List<(string Name, int Size)>>(StringComparer.Ordinal);

        foreach (var t in _reader.TypeDefinitions)
        {
            var type = _reader.GetTypeDefinition(t);
            var ns = _reader.GetString(type.Namespace);

            // Skip types in non-empty namespaces (system types, NES namespace, etc.)
            if (!string.IsNullOrEmpty(ns))
                continue;

            // Check if this is a value type (struct) by looking at the base type
            var baseType = type.BaseType;
            if (baseType.IsNil)
                continue;

            string? baseTypeName = null;
            if (baseType.Kind == HandleKind.TypeReference)
                baseTypeName = _reader.GetString(_reader.GetTypeReference((TypeReferenceHandle)baseType).Name);
            else if (baseType.Kind == HandleKind.TypeDefinition)
                baseTypeName = _reader.GetString(_reader.GetTypeDefinition((TypeDefinitionHandle)baseType).Name);

            // Value types derive from System.ValueType
            if (baseTypeName != "ValueType")
                continue;

            var typeName = _reader.GetString(type.Name);
            // Detect compiler-generated closure structs (display classes)
            if (typeName.Contains("DisplayClass"))
            {
                _closureTypes.Add(t);
                // Catalog closure fields instead of throwing — closure support is handled
                // by rewriting the IL patterns in BuildProgram6502.
                // Note: field names are keyed by simple name since IL parsing produces
                // simple names from FieldDefinition tokens (same-module references).
                // If multiple DisplayClass types have fields with the same name,
                // we detect the collision and throw a helpful error.
                foreach (var f in type.GetFields())
                {
                    var field = _reader.GetFieldDefinition(f);
                    var fieldName = _reader.GetString(field.Name);
                    var fieldType = field.DecodeSignature(new NumericTypeDecoder(), null);
                    if (fieldType is not (null or PrimitiveTypeCode.Boolean or PrimitiveTypeCode.Byte
                        or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16))
                        throw new TranspileException(
                            $"Captured variable '{fieldName}' has unsupported primitive type {fieldType}. " +
                            "Use an explicitly supported storage type (byte, sbyte, short or ushort) with conversions " +
                            "only when its range and truncation semantics are intended. Compact Int32 local proofs " +
                            "do not apply to closure fields.");
                    if (_closureFieldTypes.ContainsKey(fieldName))
                    {
                        throw new TranspileException(
                            $"Multiple closure structs capture a variable named '{fieldName}'. " +
                            "Rename one of the captured variables to avoid the collision.");
                    }
                    int fieldSize = DecodeFieldSize(field);
                    _closureFieldTypes[fieldName] = fieldSize;
                    _closureNumericFieldTypes[fieldName] = fieldType;
                }
                continue;
            }
            // Skip other compiler-generated types
            if (typeName.StartsWith("<") || typeName.Contains("__"))
                continue;

            // Detect [InlineArray(N)] on the struct itself
            int? inlineArrayLength = GetInlineArrayLength(type);

            var fields = new List<(string Name, int Size)>();
            foreach (var f in type.GetFields())
            {
                var field = _reader.GetFieldDefinition(f);
                var fieldName = _reader.GetString(field.Name);
                int fieldSize = DecodeFieldSize(field);
                // If the containing type is itself an [InlineArray(N)], its single instance
                // field represents N copies of the element type.
                if (inlineArrayLength is int nWrap && fieldSize >= 1)
                {
                    fieldSize = nWrap * fieldSize;
                    _bufferFieldSizes[(typeName, fieldName)] = fieldSize;
                }
                else
                {
                    int? bufLen = TryGetBufferFieldSize(field);
                    if (bufLen is int n)
                    {
                        fieldSize = n;
                        _bufferFieldSizes[(typeName, fieldName)] = n;
                    }
                    else if (field.DecodeSignature(new NumericTypeDecoder(), null) is PrimitiveTypeCode.Byte
                        or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16)
                    {
                        _structFieldTypes[(typeName, fieldName)] = field.DecodeSignature(new NumericTypeDecoder(), null)!.Value;
                    }
                }
                fields.Add((fieldName, fieldSize));
            }

            if (fields.Count > 0)
                result[typeName] = fields;
        }

        return result;
    }

    /// <summary>
    /// Maps <c>(structType, fieldName)</c> pairs that hold a fixed-size buffer (C# <c>fixed byte buf[N]</c>)
    /// or an <c>[InlineArray(N)]</c> element field to their total byte count. Used by
    /// <see cref="IL2NESWriter"/> to lower buffer-indexed reads/writes. Keyed by struct type
    /// so that distinct structs with same-named buffer fields don't collide.
    /// </summary>
    internal Dictionary<(string StructType, string FieldName), int> BufferFieldSizes => _bufferFieldSizes;
    readonly Dictionary<(string StructType, string FieldName), int> _bufferFieldSizes = new();

    /// <summary>The types of the 8-bit and 16-bit integer fields of user-defined structs.</summary>
    readonly Dictionary<(string StructType, string FieldName), PrimitiveTypeCode> _structFieldTypes = new();

    /// <summary>
    /// If the field is a fixed-size buffer (C# <c>fixed byte buf[N]</c>) or its value type
    /// is decorated with <c>[InlineArray(N)]</c>, returns the total byte size. Otherwise null.
    /// </summary>
    int? TryGetBufferFieldSize(FieldDefinition field)
    {
        // 1. Check for [FixedBuffer(typeof(T), N)] on the field itself.
        foreach (var attrHandle in field.GetCustomAttributes())
        {
            var attr = _reader.GetCustomAttribute(attrHandle);
            if (GetAttributeTypeName(attr) != "FixedBufferAttribute")
                continue;
            // Constructor signature: (Type, Int32). Value blob: 01 00 [type-name encoded] [int32 length] 00 00
            try
            {
                var blob = _reader.GetBlobReader(attr.Value);
                blob.ReadUInt16(); // prolog 0x0001
                // First arg: SerString — the type-name as a length-prefixed UTF-8 string.
                string? elementTypeName = blob.ReadSerializedString();
                int length = blob.ReadInt32();
                // We only support `fixed byte buf[N]`. Other element types (e.g.
                // `fixed ushort buf[N]`) would need the length multiplied by element size and
                // additional addressing work in IL2NESWriter — reject explicitly to avoid
                // silently producing wrong layouts. The serialized type name is
                // assembly-qualified, e.g. "System.Byte, System.Private.CoreLib, ...".
                bool isByte = elementTypeName != null &&
                    (elementTypeName == "System.Byte" ||
                     elementTypeName.StartsWith("System.Byte,", StringComparison.Ordinal));
                if (!isByte)
                {
                    throw new TranspileException(
                        $"Fixed buffer element type '{elementTypeName}' is not supported. " +
                        "Only `fixed byte` buffers are currently supported.");
                }
                return length;
            }
            catch (TranspileException) { throw; }
            catch (BadImageFormatException) { /* malformed attribute blob; ignore */ }
        }

        // 2. Inspect the field's signature: if it is a VALUETYPE referencing a TypeDef
        // that has [InlineArray(N)] applied, or that has explicit ClassLayout (fixed buffer
        // helper struct), treat as a buffer.
        var sig = _reader.GetBlobReader(field.Signature);
        sig.ReadByte(); // calling convention (0x06)
        byte et = sig.ReadByte();
        if (et != 0x11) // ELEMENT_TYPE_VALUETYPE
            return null;

        int token = sig.ReadCompressedInteger();
        int tableIndex = token & 0x3;
        int rowId = token >> 2;
        if (tableIndex != 0 /* TypeDef */)
            return null;
        var typeDefHandle = MetadataTokens.TypeDefinitionHandle(rowId);
        var valueTypeDef = _reader.GetTypeDefinition(typeDefHandle);

        // 2a. [InlineArray(N)] on the type.
        int? inlineLen = GetInlineArrayLength(valueTypeDef);
        if (inlineLen is int n && n > 0)
        {
            // Element size is the size of the type's single instance field
            int elementSize = 1;
            foreach (var ef in valueTypeDef.GetFields())
            {
                elementSize = DecodeFieldSize(_reader.GetFieldDefinition(ef));
                break;
            }
            if (elementSize < 1) elementSize = 1;
            return n * elementSize;
        }

        // 2b. Compiler-generated fixed-buffer helper struct (name pattern <name>e__FixedBuffer)
        // has explicit ClassLayout.Size set to the buffer's total byte count.
        var layout = valueTypeDef.GetLayout();
        if (!layout.IsDefault && layout.Size > 0)
            return layout.Size;
        return null;
    }

    /// <summary>
    /// Returns the length argument of an <c>[InlineArray(N)]</c> attribute on the type,
    /// or null if not present.
    /// </summary>
    int? GetInlineArrayLength(TypeDefinition typeDef)
    {
        foreach (var attrHandle in typeDef.GetCustomAttributes())
        {
            var attr = _reader.GetCustomAttribute(attrHandle);
            if (GetAttributeTypeName(attr) != "InlineArrayAttribute")
                continue;
            try
            {
                var blob = _reader.GetBlobReader(attr.Value);
                blob.ReadUInt16(); // prolog 0x0001
                int length = blob.ReadInt32();
                return length;
            }
            catch (BadImageFormatException) { /* malformed attribute blob; ignore */ }
        }
        return null;
    }

    /// <summary>
    /// Returns the simple name of an attribute's type (e.g. "InlineArrayAttribute").
    /// </summary>
    string GetAttributeTypeName(CustomAttribute attr)
    {
        switch (attr.Constructor.Kind)
        {
            case HandleKind.MemberReference:
                var memberRef = _reader.GetMemberReference((MemberReferenceHandle)attr.Constructor);
                if (memberRef.Parent.Kind == HandleKind.TypeReference)
                    return _reader.GetString(_reader.GetTypeReference((TypeReferenceHandle)memberRef.Parent).Name);
                if (memberRef.Parent.Kind == HandleKind.TypeDefinition)
                    return _reader.GetString(_reader.GetTypeDefinition((TypeDefinitionHandle)memberRef.Parent).Name);
                break;
            case HandleKind.MethodDefinition:
                var methodDef = _reader.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor);
                var declaringType = _reader.GetTypeDefinition(methodDef.GetDeclaringType());
                return _reader.GetString(declaringType.Name);
        }
        return string.Empty;
    }

    /// <summary>
    /// Decodes the size of a field from its signature blob.
    /// Returns -1 for array types (ELEMENT_TYPE_SZARRAY).
    /// </summary>
    int DecodeFieldSize(FieldDefinition field)
    {
        if (NumericStorage.IsWord(field.DecodeSignature(new NumericTypeDecoder(), null)))
            return 2;
        var sig = _reader.GetBlobReader(field.Signature);
        sig.ReadByte(); // field calling convention (0x06)
        byte elementType = sig.ReadByte();
        return elementType switch
        {
            0x02 => 1, // ELEMENT_TYPE_BOOLEAN
            0x04 => 1, // ELEMENT_TYPE_I1 (sbyte)
            0x05 => 1, // ELEMENT_TYPE_U1 (byte)
            0x06 => 2, // ELEMENT_TYPE_I2 (short)
            0x07 => 2, // ELEMENT_TYPE_U2 (ushort)
            0x08 => 4, // ELEMENT_TYPE_I4 (int)
            0x09 => 4, // ELEMENT_TYPE_U4 (uint)
            0x1D => -1, // ELEMENT_TYPE_SZARRAY (byte[])
            _ => 1     // Default to 1 byte for unknown types
        };
    }

    /// <summary>
    /// Builds a map of static field names to their byte sizes from assembly metadata.
    /// Uses field signatures to determine type sizes. NES is 8-bit, so int/uint are
    /// capped at 2 bytes (16-bit is sufficient for NES address math).
    /// Array fields (SZARRAY) return negative values encoding their byte count from .cctor.
    /// </summary>
    Dictionary<string, int> BuildStaticFieldSizes()
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        var arraySizes = ScanCctorArraySizes();

        foreach (var t in _reader.TypeDefinitions)
        {
            var type = _reader.GetTypeDefinition(t);
            foreach (var f in type.GetFields())
            {
                var field = _reader.GetFieldDefinition(f);
                if ((field.Attributes & FieldAttributes.Static) == 0)
                    continue;
                if ((field.Attributes & FieldAttributes.HasFieldRVA) != 0)
                    continue;
                var fieldName = _reader.GetString(field.Name);
                int size = DecodeFieldSize(field);
                if (size == -1) // SZARRAY
                {
                    size = arraySizes.TryGetValue(fieldName, out var arrSize) ? arrSize : 0;
                    result[fieldName] = -size; // negative = array with this many bytes
                }
                else
                {
                    // NES is 8-bit; cap at 2 bytes (16-bit sufficient for address math)
                    result[fieldName] = Math.Min(size, 2);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Scans static constructors (.cctor) for newarr sizes.
    /// Returns a map of field names to their array byte counts.
    /// </summary>
    Dictionary<string, int> ScanCctorArraySizes()
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in _reader.TypeDefinitions)
        {
            var type = _reader.GetTypeDefinition(t);
            foreach (var m in type.GetMethods())
            {
                var method = _reader.GetMethodDefinition(m);
                var methodName = _reader.GetString(method.Name);
                if (methodName != ".cctor")
                    continue;

                var body = _pe.GetMethodBody(method.RelativeVirtualAddress);
                var il = body.GetILReader();
                int lastLdc = 0;
                bool inArrayInit = false; // True after Newarr until Stsfld/Stloc/etc. consumes the array

                while (il.Offset < il.Length)
                {
                    var opCode = DecodeOpCode(ref il);
                    switch (opCode)
                    {
                        case ILOpCode.Ldc_i4_0: lastLdc = 0; break;
                        case ILOpCode.Ldc_i4_1: lastLdc = 1; break;
                        case ILOpCode.Ldc_i4_2: lastLdc = 2; break;
                        case ILOpCode.Ldc_i4_3: lastLdc = 3; break;
                        case ILOpCode.Ldc_i4_4: lastLdc = 4; break;
                        case ILOpCode.Ldc_i4_5: lastLdc = 5; break;
                        case ILOpCode.Ldc_i4_6: lastLdc = 6; break;
                        case ILOpCode.Ldc_i4_7: lastLdc = 7; break;
                        case ILOpCode.Ldc_i4_8: lastLdc = 8; break;
                        case ILOpCode.Ldc_i4_s: lastLdc = il.ReadSByte(); break;
                        case ILOpCode.Ldc_i4: lastLdc = il.ReadInt32(); break;
                        case ILOpCode.Newarr:
                            il.ReadInt32(); // skip type token
                            inArrayInit = true; // Track the new array through dup/ldtoken/call InitializeArray
                            break;
                        case ILOpCode.Stsfld:
                        {
                            var token = il.ReadInt32();
                            if (inArrayInit)
                            {
                                var handle = MetadataTokens.EntityHandle(token);
                                if (handle.Kind == HandleKind.FieldDefinition)
                                {
                                    var field = _reader.GetFieldDefinition((FieldDefinitionHandle)handle);
                                    var name = _reader.GetString(field.Name);
                                    result[name] = lastLdc;
                                }
                            }
                            inArrayInit = false;
                            break;
                        }
                        case ILOpCode.Dup:
                            break;
                        default:
                        {
                            var operandType = GetOperandType(opCode);
                            switch (operandType)
                            {
                                case OperandType.ShortVariable:
                                case OperandType.ShortI:
                                case OperandType.ShortBrTarget:
                                    if (il.Offset < il.Length) il.ReadByte();
                                    break;
                                case OperandType.BrTarget:
                                case OperandType.I:
                                case OperandType.Field:
                                case OperandType.Method:
                                case OperandType.Tok:
                                case OperandType.Type:
                                case OperandType.String:
                                case OperandType.Sig:
                                case OperandType.ShortR:
                                    if (il.Offset + 4 <= il.Length) il.ReadInt32();
                                    break;
                                case OperandType.I8:
                                    if (il.Offset + 8 <= il.Length) il.ReadInt64();
                                    break;
                                case OperandType.R:
                                    if (il.Offset + 8 <= il.Length) il.ReadDouble();
                                    break;
                                case OperandType.Switch:
                                    if (il.Offset + 4 <= il.Length)
                                    {
                                        int count = il.ReadInt32();
                                        for (int s = 0; s < count && il.Offset + 4 <= il.Length; s++)
                                            il.ReadInt32();
                                    }
                                    break;
                                case OperandType.Variable:
                                    if (il.Offset + 2 <= il.Length) il.ReadInt16();
                                    break;
                            }
                            break;
                        }
                    }
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Find the struct size that contains a given field name.
    /// Returns the total struct size, or 0 if no matching struct is found.
    /// </summary>
    static int FindStructSizeByField(
        string fieldName,
        Dictionary<string, List<(string Name, int Size)>> structLayouts)
    {
        foreach (var kvp in structLayouts)
        {
            foreach (var f in kvp.Value)
            {
                if (f.Name == fieldName)
                {
                    int size = 0;
                    foreach (var field in kvp.Value) size += field.Size;
                    return size;
                }
            }
        }
        return 0;
    }

    /// <summary>
    /// Scans main IL to find the local variable index that holds the closure struct instance.
    /// Looks for the pattern: ldloca.s N ... stfld closureFieldName
    /// </summary>
    int DetectClosureStructLocal(ILInstruction[] instructions)
    {
        for (int i = 0; i < instructions.Length; i++)
        {
            if (instructions[i].OpCode is not (ILOpCode.Ldloca_s or ILOpCode.Ldloca))
                continue;
            int localIdx = instructions[i].Integer ?? 0;
            // Look ahead for stfld/ldfld referencing a closure field
            for (int j = i + 1; j < Math.Min(i + 12, instructions.Length); j++)
            {
                if (instructions[j].OpCode is ILOpCode.Stfld or ILOpCode.Ldfld
                    && instructions[j].String is string fieldName
                    && _closureFieldTypes.ContainsKey(fieldName))
                {
                    return localIdx;
                }
                // Another ldloca.s means the first one was consumed
                if (instructions[j].OpCode is ILOpCode.Ldloca_s or ILOpCode.Ldloca)
                    break;
            }
        }
        return -1;
    }

    /// <summary>
    /// Detects hidden by-reference closure parameters from their metadata, including
    /// methods that only forward the context or write to captured fields.
    /// Roslyn places the closure struct ref as the LAST parameter, so for a method
    /// with N real params, arg N is the closure ref.
    /// </summary>
    void DetectClosureMethods(ReflectionCache reflectionCache)
    {
        var decoder = new ClosureParameterDecoder(_closureTypes);
        foreach (var kvp in UserMethods)
        {
            var methodName = kvp.Key;
            var parameters = _userMethodDefinitions[methodName].DecodeSignature(decoder, null).ParameterTypes;

            int closureArgIndex = -1;
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i] != ClosureParameterKind.ByReference)
                    continue;
                if (i != parameters.Length - 1)
                    throw new TranspileException(
                        "Only a single trailing closure context parameter is supported.", methodName);
                closureArgIndex = i;
            }

            if (closureArgIndex < 0)
                continue;

            _closureMethodArgIndex[methodName] = closureArgIndex;

            // Adjust metadata: remove the closure struct parameter (always last)
            if (UserMethodMetadata.TryGetValue(methodName, out var meta))
            {
                int newParamCount = meta.argCount - 1;
                // Remove the last element from isArrayParam (the closure ref)
                bool[] newIsArrayParam = newParamCount > 0
                    ? meta.isArrayParam.Take(newParamCount).ToArray()
                    : Array.Empty<bool>();
                UserMethodMetadata[methodName] = (newParamCount, meta.hasReturnValue, newIsArrayParam);
                // Re-register with corrected param count
                reflectionCache.RegisterUserMethod(methodName, newParamCount, meta.hasReturnValue);
                _logger.WriteLine($"Closure method '{methodName}': adjusted params {meta.argCount} → {newParamCount} (closure at arg {closureArgIndex})");
            }
        }
    }

    /// <summary>
    /// Pre-allocates zero-page addresses for scalar closure fields.
    /// Byte[] fields don't need addresses (they use ROM data labels).
    /// </summary>
    void PreAllocateClosureFields(ref int staticFieldBytes)
    {
        foreach (var kvp in _closureFieldTypes.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (kvp.Value == -1) continue; // byte[] fields use ROM labels, not RAM
            int size = Math.Min(kvp.Value, 2); // NES is 8-bit; 16-bit is max for address math
            _closureFieldAddresses[kvp.Key] = (ushort)(NESConstants.LocalStackBase + staticFieldBytes);
            staticFieldBytes += size;
            if (staticFieldBytes > NESConstants.MaxLocalBytes)
                throw new TranspileException(
                    $"Static and closure fields require {staticFieldBytes} bytes but only {NESConstants.MaxLocalBytes} bytes are available " +
                    $"in NES RAM (${NESConstants.LocalStackBase:X4}–$07FF). Reduce the number or size of fields.");
            _logger.WriteLine($"Closure field '{kvp.Key}' allocated at ${_closureFieldAddresses[kvp.Key]:X4} ({size} byte{(size > 1 ? "s" : "")})");
        }
    }
}
