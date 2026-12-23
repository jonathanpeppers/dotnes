using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using dotnes.ObjectModel;

namespace dotnes;

/// <summary>
/// IL parsing — reads method bodies, decodes IL instructions, and extracts array initializer data.
/// </summary>
partial class Transpiler
{
    /// <summary>
    /// Based on: https://github.com/icsharpcode/ILSpy/blob/8c508d9bbbc6a21cc244e930122ff5bca19cd11c/ILSpy/Analyzers/Builtin/MethodUsesAnalyzer.cs#L51
    /// </summary>
    public IEnumerable<ILInstruction> ReadStaticVoidMain()
    {
        _byteHelperDefinitions.Clear();
        _ambiguousByteHelperNames = false;
        DiscoverManagedBanks();
        GetUsedMethods(_reader);
        var arrayValues = GetArrayValues(_reader);
        int entryPointToken = _pe.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress ?? 0;

        foreach (var h in _reader.MethodDefinitions)
        {
            var methodDef = _reader.GetMethodDefinition(h);
            if ((methodDef.Attributes & MethodAttributes.Static) == 0)
                continue;

            var methodName = _reader.GetString(methodDef.Name);
            bool isEntryPoint = MetadataTokens.GetToken(h) == entryPointToken;

            // Skip compiler-emitted helper methods in <PrivateImplementationDetails> and similar
            // synthesized types (e.g. C# 12 inline-array helpers: InlineArrayAsSpan,
            // InlineArrayElementRef, InlineArrayFirstElementRef).
            // The PE entry point itself may be synthesized, as with F# main@.
            var declType = _reader.GetTypeDefinition(methodDef.GetDeclaringType());
            var declTypeName = _reader.GetString(declType.Name);
            if (declTypeName.StartsWith("<") && !isEntryPoint)
                continue;

            if (isEntryPoint || methodName == "Main" || methodName == "<Main>$")
            {
                ReadNumericTypes(methodDef, "main");
                // Parse exception regions (try/finally) before yielding instructions
                MainExceptionRegions = ParseExceptionRegions(methodDef);

                // Yield main method instructions
                foreach (var instruction in ReadMethodBody(methodDef, arrayValues))
                    yield return instruction;
            }
            else if (!methodName.StartsWith("."))
            {
                // Check for extern methods (static extern — no IL body)
                if ((methodDef.Attributes & MethodAttributes.PinvokeImpl) != 0
                    || methodDef.RelativeVirtualAddress == 0)
                {
                    // Clean up compiler-generated name (same as user methods)
                    string externName = methodName;
                    if (externName.StartsWith("<"))
                    {
                        int gIdx = externName.IndexOf(">g__");
                        if (gIdx >= 0)
                        {
                            int nameStart = gIdx + 4;
                            int pipeIdx = externName.IndexOf('|', nameStart);
                            externName = pipeIdx > nameStart ? externName.Substring(nameStart, pipeIdx - nameStart) : externName.Substring(nameStart);
                        }
                    }
                    {
                        ReadNumericTypes(methodDef, externName);
                        var esig = _reader.GetBlobReader(methodDef.Signature);
                        esig.ReadByte(); // calling convention
                        int eParamCount = esig.ReadCompressedInteger();
                        byte eRetTypeByte = esig.ReadByte(); // ELEMENT_TYPE_VOID = 0x01
                        bool eHasReturnValue = eRetTypeByte != 0x01;
                        ExternMethods[externName] = (eParamCount, eHasReturnValue);
                    }
                    continue;
                }

                // Extract clean name for user-defined methods
                // Normal methods: use name as-is
                // Local functions: compiler generates names like <<Main>$>g__fade_in|0_0
                string cleanName;
                if (methodName.StartsWith("<"))
                {
                    // Try to extract local function name: pattern is >g__NAME|
                    int gIdx = methodName.IndexOf(">g__");
                    if (gIdx < 0) continue; // skip compiler-generated methods that aren't local functions
                    int nameStart = gIdx + 4;
                    int pipeIdx = methodName.IndexOf('|', nameStart);
                    cleanName = pipeIdx > nameStart ? methodName.Substring(nameStart, pipeIdx - nameStart) : methodName.Substring(nameStart);
                }
                else
                {
                    cleanName = methodName;
                }
                if (_managedMethodNames.TryGetValue(h, out var bankedName))
                    cleanName = bankedName;

                // User-defined method: read and store its IL
                ReadNumericTypes(methodDef, cleanName);
                var instructions = ReadMethodBody(methodDef, arrayValues).ToArray();
                UserMethods[cleanName] = instructions;
                _userMethodDefinitions[cleanName] = methodDef;
                RecordByteHelperDefinition(cleanName, methodDef);

                // Parse exception regions (try/finally) for user methods
                var userRegions = ParseExceptionRegions(methodDef);
                if (userRegions.Length > 0)
                    UserMethodExceptionRegions[cleanName] = userRegions;

                var signature = methodDef.DecodeSignature(new ArrayTypeDecoder(), null);
                int paramCount = signature.ParameterTypes.Length;
                bool hasReturnValue = signature.ReturnType != ArraySignatureType.Void;
                if (signature.ReturnType is ArraySignatureType.ByteArray or ArraySignatureType.UnsupportedArray)
                    throw new TranspileException("Returning array references from helpers is not supported.", cleanName);
                if (signature.ParameterTypes.Contains(ArraySignatureType.UnsupportedArray))
                    throw new TranspileException("Only existing fixed byte[] arrays can be passed to helpers; other array element types, ranks, and ref array parameters are not supported.", cleanName);
                bool[] isArrayParam = signature.ParameterTypes.Select(type => type == ArraySignatureType.ByteArray).ToArray();
                if (isArrayParam.Contains(true) &&
                    (signature.ParameterTypes.Contains(ArraySignatureType.Other) ||
                     signature.ReturnType == ArraySignatureType.Other))
                    _unsupportedArrayHelperSignatures.Add(cleanName);
                UserMethodMetadata[cleanName] = (paramCount, hasReturnValue, isArrayParam);
            }
        }
    }

    /// <summary>
    /// Parses structured exception handling (SEH) clauses from a method body.
    /// Only try/finally regions are supported; try/catch and filters produce an error.
    /// </summary>
    TryFinallyRegion[] ParseExceptionRegions(MethodDefinition methodDef)
    {
        var body = _pe.GetMethodBody(methodDef.RelativeVirtualAddress);
        if (body.ExceptionRegions.Length == 0)
            return [];

        var regions = new List<TryFinallyRegion>();
        foreach (var region in body.ExceptionRegions)
        {
            switch (region.Kind)
            {
                case ExceptionRegionKind.Finally:
                    regions.Add(new TryFinallyRegion(
                        region.TryOffset, region.TryLength,
                        region.HandlerOffset, region.HandlerLength));
                    break;
                case ExceptionRegionKind.Catch:
                    throw new TranspileException(
                        "try/catch blocks are not supported on the NES. " +
                        "Only try/finally is supported (for 'using' statements).", null);
                default:
                    throw new TranspileException(
                        $"Exception region kind '{region.Kind}' is not supported on the NES.", null);
            }
        }
        return regions.ToArray();
    }

    IEnumerable<ILInstruction> ReadMethodBody(MethodDefinition methodDef, Dictionary<string, ArrayValue> arrayValues)
    {
        var body = _pe.GetMethodBody(methodDef.RelativeVirtualAddress);
        var blob = body.GetILReader();

        while (blob.RemainingBytes > 0)
        {
            int offset = blob.Offset;
            ILOpCode opCode = DecodeOpCode(ref blob);

            OperandType operandType = GetOperandType(opCode);
            string? stringValue = null;
            int? intValue = null;
            ImmutableArray<byte>? byteValue = null;
            MethodSignature<PrimitiveTypeCode?>? callSignature = null;

            switch (operandType)
            {
                case OperandType.Field:
                case OperandType.Method:
                case OperandType.Sig:
                case OperandType.Tok:
                    var entity = MetadataTokens.EntityHandle(blob.ReadInt32());
                    if (entity.IsNil)
                        continue;

                    switch (entity.Kind)
                    {
                        case HandleKind.TypeDefinition:
                            stringValue = _reader.GetString(_reader.GetTypeDefinition((TypeDefinitionHandle)entity).Name);
                            break;
                        case HandleKind.TypeReference:
                            stringValue = _reader.GetString(_reader.GetTypeReference((TypeReferenceHandle)entity).Name);
                            break;
                        case HandleKind.MethodDefinition:
                            var method = _reader.GetMethodDefinition((MethodDefinitionHandle)entity);
                            if (opCode == ILOpCode.Call)
                                callSignature = method.DecodeSignature(new NumericTypeDecoder(), null);
                            stringValue = _reader.GetString(method.Name);
                            // Clean up compiler-generated local function names
                            // Pattern: <<Main>$>g__fade_in|0_0 → fade_in
                            if (stringValue.StartsWith("<"))
                            {
                                int gIdx = stringValue.IndexOf(">g__");
                                if (gIdx >= 0)
                                {
                                    int nameStart = gIdx + 4;
                                    int pipeIdx = stringValue.IndexOf('|', nameStart);
                                    stringValue = pipeIdx > nameStart ? stringValue.Substring(nameStart, pipeIdx - nameStart) : stringValue.Substring(nameStart);
                                }
                            }
                            if (_managedMethodNames.TryGetValue((MethodDefinitionHandle)entity, out var bankedMethod))
                                stringValue = bankedMethod;
                            break;
                        case HandleKind.MemberReference:
                            var member = _reader.GetMemberReference((MemberReferenceHandle)entity);
                            stringValue = GetQualifiedMemberName(member);
                            if (opCode == ILOpCode.Call)
                                callSignature = member.DecodeMethodSignature(new NumericTypeDecoder(), null);
                            if (stringValue is "InitializeArray" or "RuntimeHelpers.InitializeArray")
                            {
                                // HACK: skip for now
                                continue;
                            }
                            break;
                        case HandleKind.MethodSpecification:
                            // Generic method instantiation (e.g., Array.Fill<byte>)
                            var methodSpec = _reader.GetMethodSpecification((MethodSpecificationHandle)entity);
                            if (methodSpec.Method.Kind == HandleKind.MemberReference)
                            {
                                stringValue = GetQualifiedMemberName(_reader.GetMemberReference((MemberReferenceHandle)methodSpec.Method));
                                if (opCode == ILOpCode.Call)
                                    callSignature = _reader.GetMemberReference((MemberReferenceHandle)methodSpec.Method)
                                        .DecodeMethodSignature(new NumericTypeDecoder(), null);
                            }
                            else if (methodSpec.Method.Kind == HandleKind.MethodDefinition)
                            {
                                stringValue = _reader.GetString(_reader.GetMethodDefinition((MethodDefinitionHandle)methodSpec.Method).Name);
                                if (opCode == ILOpCode.Call)
                                    callSignature = _reader.GetMethodDefinition((MethodDefinitionHandle)methodSpec.Method)
                                        .DecodeSignature(new NumericTypeDecoder(), null);
                            }
                            break;
                        case HandleKind.FieldDefinition:
                            var field = _reader.GetFieldDefinition((FieldDefinitionHandle)entity);
                            var fieldName = _reader.GetString(field.Name);
                            if ((field.Attributes & FieldAttributes.HasFieldRVA) != 0)
                            {
                                if (arrayValues.TryGetValue (fieldName, out var value))
                                {
                                    byteValue = value.Value;
                                    break;
                                }
                            }
                            // Non-RVA fields are passed as string operands
                            stringValue = fieldName;
                            break;
                    }
                    break;
                // 64-bit
                case OperandType.I8:
                case OperandType.R:
                    goto default;
                // 32-bit
                case OperandType.BrTarget:
                case OperandType.I:
                case OperandType.ShortR:
                    intValue = blob.ReadInt32();
                    break;
                case OperandType.Type:
                    {
                        var token = blob.ReadInt32();
                        intValue = token;
                        // Resolve type name for Newarr/Ldelema (e.g. "Byte", "UInt16", "Actor")
                        if (opCode == ILOpCode.Newarr || opCode == ILOpCode.Ldelema)
                        {
                            var handle = MetadataTokens.EntityHandle(token);
                            if (handle.Kind == HandleKind.TypeReference)
                                stringValue = _reader.GetString(_reader.GetTypeReference((TypeReferenceHandle)handle).Name);
                            else if (handle.Kind == HandleKind.TypeDefinition)
                                stringValue = _reader.GetString(_reader.GetTypeDefinition((TypeDefinitionHandle)handle).Name);
                        }
                    }
                    break;
                case OperandType.String:
                    stringValue = _reader.GetUserString(MetadataTokens.UserStringHandle(blob.ReadInt32()));
                    break;
                // (n + 1) * 32-bit
                case OperandType.Switch:
                    {
                        uint n = blob.ReadUInt32();
                        intValue = (int)n;
                        // Pack all target offsets as raw bytes
                        var targets = new byte[n * 4];
                        for (int ti = 0; ti < (int)n; ti++)
                        {
                            int target = blob.ReadInt32();
                            var targetBytes = BitConverter.GetBytes(target);
                            Array.Copy(targetBytes, 0, targets, ti * 4, 4);
                        }
                        byteValue = targets.ToImmutableArray();
                    }
                    break;
                // 16-bit
                case OperandType.Variable:
                    intValue = blob.ReadInt16();
                    break;
                // 8-bit
                case OperandType.ShortVariable:
                case OperandType.ShortBrTarget:
                case OperandType.ShortI:
                    intValue = blob.ReadByte();
                    break;
                case OperandType.None:
                    break;
                default:
                    throw new NotSupportedException($"{opCode}, OperandType={operandType} is not supported.");
            }

            // Normalize property accessor calls to field operations:
            // Call get_oam_off → Ldsfld oam_off, Call set_oam_off → Stsfld oam_off
            if (opCode == ILOpCode.Call && stringValue == "get_oam_off")
            {
                opCode = ILOpCode.Ldsfld;
                stringValue = nameof(NESLib.oam_off);
            }
            else if (opCode == ILOpCode.Call && stringValue == "set_oam_off")
            {
                opCode = ILOpCode.Stsfld;
                stringValue = nameof(NESLib.oam_off);
            }

            yield return new ILInstruction(opCode, offset, intValue, stringValue, byteValue)
            {
                CallSignature = opCode == ILOpCode.Call && callSignature is { } signature
                    ? (signature.ParameterTypes.Length + (signature.Header.IsInstance ? 1 : 0),
                        signature.ReturnType != PrimitiveTypeCode.Void) : null,
                CallLastParameterType = opCode == ILOpCode.Call && callSignature is { ParameterTypes.Length: > 0 } parameters
                    ? parameters.ParameterTypes[parameters.ParameterTypes.Length - 1] : null
            };
        }
    }

    /// <summary>
    /// Gets the method name from a MemberReference, qualified with the declaring type
    /// for BCL methods (e.g., "Array.Fill") to avoid collisions with user functions.
    /// NESLib methods remain unqualified (e.g., "pal_col"), with aliases resolved ("rand" is "rand8").
    /// Member references whose parent is a multi-dimensional byte array TypeSpec
    /// (e.g. <c>byte[,]::Get</c>) are mapped to synthetic names that
    /// <see cref="IL2NESWriter"/> recognises (<c>Array2D.Byte.Ctor/Get/Set</c>).
    /// </summary>
    string GetQualifiedMemberName(MemberReference member)
    {
        string name = _reader.GetString(member.Name);
        var parent = member.Parent;
        string? typeName = null;
        if (parent.Kind == HandleKind.TypeReference)
            typeName = _reader.GetString(_reader.GetTypeReference((TypeReferenceHandle)parent).Name);
        else if (parent.Kind == HandleKind.TypeDefinition)
            typeName = _reader.GetString(_reader.GetTypeDefinition((TypeDefinitionHandle)parent).Name);
        else if (parent.Kind == HandleKind.TypeSpecification)
        {
            // Multi-dimensional array method references (rectangular arrays use a
            // TypeSpecification parent because the type isn't a SZARRAY vector).
            if (TryGetMultiDimByteArrayRank((TypeSpecificationHandle)parent, out int rank))
            {
                if (rank != 2)
                    throw new TranspileException(
                        $"Multi-dimensional arrays of rank {rank} are not supported on the NES. " +
                        "Only rank-2 (byte[,]) rectangular arrays are supported.", null);
                return name switch
                {
                    ".ctor" => "Array2D.Byte.Ctor",
                    "Get" => "Array2D.Byte.Get",
                    "Set" => "Array2D.Byte.Set",
                    "Address" => "Array2D.Byte.Address",
                    _ => $"Array2D.Byte.{name}",
                };
            }
        }
        if (typeName == "NESLib")
            return ResolveNESLibAlias(name);
        if (typeName != null)
            return $"{typeName}.{name}";
        return name;
    }

    /// <summary>
    /// Decodes a TypeSpecification signature and returns true if it represents a
    /// rectangular array of <c>byte</c> (ELEMENT_TYPE_ARRAY of ELEMENT_TYPE_U1).
    /// </summary>
    bool TryGetMultiDimByteArrayRank(TypeSpecificationHandle handle, out int rank)
    {
        rank = 0;
        var typeSpec = _reader.GetTypeSpecification(handle);
        var sig = _reader.GetBlobReader(typeSpec.Signature);
        if (sig.RemainingBytes < 3)
            return false;
        // ELEMENT_TYPE_ARRAY = 0x14
        if (sig.ReadByte() != 0x14)
            return false;
        // Element type: ELEMENT_TYPE_U1 (byte) = 0x05
        if (sig.ReadByte() != 0x05)
            return false;
        rank = sig.ReadCompressedInteger();
        return rank >= 1;
    }

    void GetUsedMethods(MetadataReader reader)
    {
        TypeReferenceHandle? neslib = null;

        // Find the TypeReference to NES.NESLib
        foreach (var t in reader.TypeReferences)
        {
            var type = reader.GetTypeReference(t);
            string ns = reader.GetString(type.Namespace);
            if (ns != nameof(NES))
                continue;

            string typeName = reader.GetString(type.Name);
            if (typeName != nameof(NESLib))
                continue;

            neslib = t;
            break;
        }

        if (neslib is null)
            throw new InvalidOperationException("Did not find TypeReference to NES.NESLib!");

        // Find any methods that are used in NES.NESLib
        foreach (var m in reader.MemberReferences)
        {
            var member = reader.GetMemberReference(m);
            if (member.Parent != neslib.Value)
                continue;
            UsedMethods.Add(ResolveNESLibAlias(reader.GetString(member.Name)));
        }
    }

    /// <summary>
    /// Maps NESLib methods that are only another name for a built-in to that built-in,
    /// so the call and the subroutine that gets linked agree.
    /// </summary>
    static string ResolveNESLibAlias(string name) =>
        name == nameof(NESLib.rand) ? nameof(NESLib.rand8) : name;

    Dictionary<string, ArrayValue> GetArrayValues(MetadataReader reader)
    {
        var dictionary = new Dictionary<string, ArrayValue>(StringComparer.Ordinal);

        foreach (var t in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(t);
            var ns = reader.GetString(type.Namespace);
            if (!string.IsNullOrEmpty(ns))
                continue;

            var typeName = reader.GetString(type.Name);
            if (typeName == "<PrivateImplementationDetails>")
            {
                foreach (var f in type.GetFields())
                {
                    var field = reader.GetFieldDefinition(f);
                    var fieldName = reader.GetString(field.Name);
                    if ((field.Attributes & FieldAttributes.HasFieldRVA) != 0)
                    {
                        int rva = field.GetRelativeVirtualAddress();
                        int size = field.DecodeSignature(new FieldSizeDecoder(), default);
                        var sectionData = _pe.GetSectionData(rva);
                        dictionary.Add(fieldName, new ArrayValue(fieldName, sectionData, size));
                    }
                }
                break;
            }
        }

        return dictionary;
    }

    static ILOpCode DecodeOpCode(ref BlobReader blob)
    {
        byte opCodeByte = blob.ReadByte();
        return (ILOpCode)(opCodeByte == 0xFE ? 0xFE00 + blob.ReadByte() : opCodeByte);
    }

    static readonly byte[] operandTypes = [(byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.ShortVariable, (byte)OperandType.ShortVariable, (byte)OperandType.ShortVariable, (byte)OperandType.ShortVariable, (byte)OperandType.ShortVariable, (byte)OperandType.ShortVariable, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.ShortI, (byte)OperandType.I, (byte)OperandType.I8, (byte)OperandType.ShortR, (byte)OperandType.R, 255, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.Method, (byte)OperandType.Method, (byte)OperandType.Sig, (byte)OperandType.None, (byte)OperandType.ShortBrTarget, (byte)OperandType.ShortBrTarget, (byte)OperandType.ShortBrTarget, (byte)OperandType.ShortBrTarget, (byte)OperandType.ShortBrTarget, (byte)OperandType.ShortBrTarget, (byte)OperandType.ShortBrTarget, (byte)OperandType.ShortBrTarget, (byte)OperandType.ShortBrTarget, (byte)OperandType.ShortBrTarget, (byte)OperandType.ShortBrTarget, (byte)OperandType.ShortBrTarget, (byte)OperandType.ShortBrTarget, (byte)OperandType.BrTarget, (byte)OperandType.BrTarget, (byte)OperandType.BrTarget, (byte)OperandType.BrTarget, (byte)OperandType.BrTarget, (byte)OperandType.BrTarget, (byte)OperandType.BrTarget, (byte)OperandType.BrTarget, (byte)OperandType.BrTarget, (byte)OperandType.BrTarget, (byte)OperandType.BrTarget, (byte)OperandType.BrTarget, (byte)OperandType.BrTarget, (byte)OperandType.Switch, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.Method, (byte)OperandType.Type, (byte)OperandType.Type, (byte)OperandType.String, (byte)OperandType.Method, (byte)OperandType.Type, (byte)OperandType.Type, (byte)OperandType.None, 255, 255, (byte)OperandType.Type, (byte)OperandType.None, (byte)OperandType.Field, (byte)OperandType.Field, (byte)OperandType.Field, (byte)OperandType.Field, (byte)OperandType.Field, (byte)OperandType.Field, (byte)OperandType.Type, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.Type, (byte)OperandType.Type, (byte)OperandType.None, (byte)OperandType.Type, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.Type, (byte)OperandType.Type, (byte)OperandType.Type, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, 255, 255, 255, 255, 255, 255, 255, (byte)OperandType.Type, (byte)OperandType.None, 255, 255, (byte)OperandType.Type, 255, 255, 255, 255, 255, 255, 255, 255, 255, (byte)OperandType.Tok, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.BrTarget, (byte)OperandType.ShortBrTarget, (byte)OperandType.None, (byte)OperandType.None, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.Method, (byte)OperandType.Method, 255, (byte)OperandType.Variable, (byte)OperandType.Variable, (byte)OperandType.Variable, (byte)OperandType.Variable, (byte)OperandType.Variable, (byte)OperandType.Variable, (byte)OperandType.None, 255, (byte)OperandType.None, (byte)OperandType.ShortI, (byte)OperandType.None, (byte)OperandType.None, (byte)OperandType.Type, (byte)OperandType.Type, (byte)OperandType.None, (byte)OperandType.None, 255, (byte)OperandType.None, 255, (byte)OperandType.Type, (byte)OperandType.None, (byte)OperandType.None,];

    static OperandType GetOperandType(ILOpCode opCode)
    {
        ushort index = (ushort)((((int)opCode & 0x200) >> 1) | ((int)opCode & 0xff));
        if (index >= operandTypes.Length)
            return (OperandType)255;
        return (OperandType)operandTypes[index];
    }

    enum OperandType
    {
        BrTarget,
        Field,
        I,
        I8,
        Method,
        None,
        R = 7,
        Sig = 9,
        String,
        Switch,
        Tok,
        Type,
        Variable,
        ShortBrTarget,
        ShortI,
        ShortR,
        ShortVariable
    }
}
