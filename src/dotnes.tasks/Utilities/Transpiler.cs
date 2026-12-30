using System.Buffers;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using dotnes.ObjectModel;
using static dotnes.ObjectModel.Asm;

namespace dotnes;

partial class Transpiler : IDisposable
{
    readonly PEReader _pe;
    readonly MetadataReader _reader;
    readonly IList<AssemblyReader> _assemblyFiles;
    readonly ILogger _logger;
    readonly string _mirroring;
    readonly bool _battery;
    readonly int _mapper;
    readonly int _prgBanks;
    readonly int _chrBanks;
    readonly bool _mmc3BankedLayout;
    readonly IReadOnlyList<BankedRomAsset> _prgBankAssets;
    readonly IReadOnlyList<BankedRomAsset> _chrBankAssets;

    internal bool LeaveAssemblyReadersOpen { get; init; }

    /// <summary>
    /// A list of methods that were found to be used in the IL code
    /// </summary>
    public HashSet<string> UsedMethods { get; private set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// User-defined methods (name -> IL instructions).
    /// Populated by ReadStaticVoidMain().
    /// </summary>
    public Dictionary<string, ILInstruction[]> UserMethods { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// User-defined method metadata (name -> arg count, has return value, param types).
    /// Populated by ReadStaticVoidMain().
    /// </summary>
    public Dictionary<string, (int argCount, bool hasReturnValue, bool[] isArrayParam)> UserMethodMetadata { get; } = new(StringComparer.Ordinal);
    readonly HashSet<string> _unsupportedArrayHelperSignatures = new(StringComparer.Ordinal);

    /// <summary>
    /// Extern methods declared with 'static extern' (name -> arg count, has return value).
    /// These map to labels in external .s assembly files (cc65 convention: _name).
    /// </summary>
    public Dictionary<string, (int argCount, bool hasReturnValue)> ExternMethods { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Exception regions (try/finally) for the main method.
    /// Populated by ReadStaticVoidMain().
    /// </summary>
    internal TryFinallyRegion[] MainExceptionRegions { get; private set; } = [];

    /// <summary>
    /// Exception regions (try/finally) for user-defined methods (name -> regions).
    /// Populated by ReadStaticVoidMain().
    /// </summary>
    internal Dictionary<string, TryFinallyRegion[]> UserMethodExceptionRegions { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Closure field types: field name → size (-1 for byte[], positive for scalars).
    /// Populated by DetectStructLayouts() when compiler-generated DisplayClass types are found.
    /// </summary>
    readonly Dictionary<string, int> _closureFieldTypes = new(StringComparer.Ordinal);

    /// <summary>
    /// Closure field labels: field name → byte array label (for byte[] fields only).
    /// Shared between main and user method writers. Populated during main transpilation.
    /// </summary>
    readonly Dictionary<string, string> _closureFieldLabels = new(StringComparer.Ordinal);

    /// <summary>
    /// Closure field addresses: field name → zero-page address (for scalar fields only).
    /// Pre-allocated before transpilation and shared between all writers.
    /// </summary>
    readonly Dictionary<string, ushort> _closureFieldAddresses = new(StringComparer.Ordinal);

    /// <summary>
    /// Closure method info: method name → IL arg index of the closure struct ref parameter.
    /// Roslyn places the closure struct ref as the LAST parameter.
    /// </summary>
    readonly Dictionary<string, int> _closureMethodArgIndex = new(StringComparer.Ordinal);

    /// <summary>
    /// The local variable index in main that holds the closure struct instance (-1 if no closure).
    /// </summary>
    int _closureStructLocalIndex = -1;

    public Transpiler(
        Stream stream,
        IList<AssemblyReader> assemblyFiles,
        ILogger? logger = null,
        string mirroring = "Horizontal",
        int mapper = 0,
        int prgBanks = 2,
        int chrBanks = 1,
        bool battery = false,
        bool mmc3BankedLayout = false,
        IReadOnlyList<BankedRomAsset>? prgBankAssets = null,
        IReadOnlyList<BankedRomAsset>? chrBankAssets = null,
        IReadOnlyList<ManagedCodeBank>? managedCodeBanks = null,
        int? mmc3ManagedHomeBank = null,
        Mmc3ManagedInterruptContract mmc3ManagedInterruptContract = Mmc3ManagedInterruptContract.None,
        IReadOnlyList<NativeRamCode>? nativeRamCode = null)
    {
        _pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        try
        {
            _reader = _pe.GetMetadataReader();
        }
        catch
        {
            _pe.Dispose();
            throw;
        }
        _assemblyFiles = assemblyFiles;
        _logger = logger ?? new NullLogger();
        _mirroring = mirroring;
        _battery = battery;
        _mapper = mapper;
        _prgBanks = prgBanks;
        _chrBanks = chrBanks;
        _mmc3BankedLayout = mmc3BankedLayout;
        _prgBankAssets = prgBankAssets ?? Array.Empty<BankedRomAsset>();
        _chrBankAssets = chrBankAssets ?? Array.Empty<BankedRomAsset>();
        _managedCodeBanks = managedCodeBanks ?? Array.Empty<ManagedCodeBank>();
        _managedHomeBank = mmc3ManagedHomeBank;
        _managedInterruptContract = mmc3ManagedInterruptContract;
        _nativeRamCode = nativeRamCode ?? Array.Empty<NativeRamCode>();
    }

    public void Write(Stream stream)
    {
        ValidateRomConfiguration();

        byte[]? chrData = null;
        int prgUsed = 0, chrUsed = 0;
        const int vectorAddressesSize = 6;

        if (_chrBanks > 0)
        {
            if (_assemblyFiles.Count == 0 && (!_mmc3BankedLayout || _chrBankAssets.Count == 0))
                throw new InvalidOperationException("At least one assembly file with a 'CHARS' segment must be present!");

            // Collect CHARS segments from all assembly files and concatenate them.
            // This supports both single-file CHR (e.g., chr_generic.s with one bank)
            // and multi-file CHR (e.g., chr_slideshow_0.s + chr_slideshow_1.s for CNROM).
            // Each CHARS segment is padded to the 8 KB bank boundary so that multiple
            // banks align correctly (important for mappers like CNROM that switch CHR banks).
            var chrBytes = new List<byte>();
            foreach (var assemblyFile in _assemblyFiles)
            {
                foreach (var segment in assemblyFile.GetSegments())
                {
                    if (segment.Name == "CHARS")
                    {
                        chrBytes.AddRange(segment.Bytes);
                        chrUsed += segment.Bytes.Length;

                        // Pad this segment to the next 8 KB boundary
                        int remainder = segment.Bytes.Length % NESWriter.CHR_ROM_BLOCK_SIZE;
                        if (remainder > 0)
                        {
                            int bankPadding = NESWriter.CHR_ROM_BLOCK_SIZE - remainder;
                            chrBytes.AddRange(new byte[bankPadding]);
                        }
                    }
                }
            }

            if (chrBytes.Count == 0 && (!_mmc3BankedLayout || _chrBankAssets.Count == 0))
                throw new InvalidOperationException("At least one 'CHARS' segment must be present in the assembly files!");

            chrData = chrBytes.ToArray();
        }

        _logger.WriteLine($"Building program...");

        // Build the complete program using single-pass transpilation
        BankedCompilation? banked = null;
        ushort sizeOfMain, locals;
        var program = _managedCodeBanks.Count == 0
            ? CompileProgram(out sizeOfMain, out locals)
            : (banked = CompileManagedProgram(out sizeOfMain, out locals)).FixedProgram;
        _logger.WriteLine($"Size of main: {sizeOfMain}, locals: {locals}");

        // Managed vectors are bound after coordinated linking and mapper preparation.
        ushort nmi_data = 0, irq_data = 0;
        if (banked == null)
        {
            program.ResolveAndRelaxBranches();
            var labels = program.GetLabels();
            if (!labels.TryGetValue(NESConstants._nmi, out nmi_data))
                throw new InvalidOperationException($"Required label '{NESConstants._nmi}' not found in resolved program labels.");
            if (!labels.TryGetValue(NESConstants.irq_with_callback, out irq_data) &&
                !labels.TryGetValue(NESConstants._irq, out irq_data))
                throw new InvalidOperationException($"Required label '{NESConstants._irq}' not found in resolved program labels.");
        }
        byte[] prgImage;
        if (_mmc3BankedLayout)
        {
            prgImage = Mmc3BankLayout.BuildPrgImage(
                program, _prgBanks, _prgBankAssets, nmi_data, irq_data,
                banked?.Regions, banked == null ? null : programs => PrepareManagedMapperContext(programs, banked.PrgAssets),
                banked?.PrgAssets);
            if (banked != null)
            {
                _logger.WriteLine(
                    $"Managed MMC3 fixed program: {program.TotalSize}/{Mmc3BankLayout.ResetStubAddress - Mmc3BankLayout.FixedProgramAddress} bytes.");
                foreach (var region in banked.Regions)
                    _logger.WriteLine(
                        $"Managed region '{region.Placement.Name}': {region.Program.TotalSize}/{region.Placement.Size} bytes, physical bank {region.Placement.Bank}, CPU ${region.Program.BaseAddress:X4}.");
            }
        }
        else
        {
            ushort reset_data = program.BaseAddress;
            var programBytes = program.ToBytes();
            prgUsed = programBytes.Length;
            int totalPrgSize = checked(_prgBanks * NESWriter.PRG_ROM_BLOCK_SIZE);
            if (programBytes.Length > totalPrgSize - vectorAddressesSize)
            {
                throw new InvalidOperationException(
                    $"Program ({programBytes.Length} bytes) exceeds declared PRG ROM capacity " +
                    $"({totalPrgSize - vectorAddressesSize} bytes plus vectors for {_prgBanks} bank(s)).");
            }

            prgImage = new byte[totalPrgSize];
            Array.Copy(programBytes, prgImage, programBytes.Length);
            int vectorOffset = prgImage.Length - vectorAddressesSize;
            prgImage[vectorOffset] = (byte)nmi_data;
            prgImage[vectorOffset + 1] = (byte)(nmi_data >> 8);
            prgImage[vectorOffset + 2] = (byte)reset_data;
            prgImage[vectorOffset + 3] = (byte)(reset_data >> 8);
            prgImage[vectorOffset + 4] = (byte)irq_data;
            prgImage[vectorOffset + 5] = (byte)(irq_data >> 8);
        }

        byte[] chrImage = Array.Empty<byte>();
        if (_chrBanks > 0)
        {
            if (_mmc3BankedLayout)
            {
                chrImage = Mmc3BankLayout.BuildChrImage(
                    chrData ?? Array.Empty<byte>(), _chrBanks, _chrBankAssets);
            }
            else
            {
                int totalChrSize = checked(_chrBanks * NESWriter.CHR_ROM_BLOCK_SIZE);
                if (chrData!.Length > totalChrSize)
                {
                    throw new InvalidOperationException(
                        $"CHR data ({chrData.Length} bytes) exceeds declared CHR ROM size " +
                        $"({totalChrSize} bytes for {_chrBanks} bank(s)). Check NESChrBanks or CHR assembly files.");
                }
                chrImage = new byte[totalChrSize];
                Array.Copy(chrData, chrImage, chrData.Length);
            }
        }

        if (stream is MemoryStream memory)
        {
            const int headerSize = 16;
            int requiredCapacity = checked((int)memory.Position + headerSize + prgImage.Length + chrImage.Length);
            if (memory.Capacity < requiredCapacity)
                memory.Capacity = requiredCapacity;
        }

        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        _logger.WriteLine($"Writing header (mapper={_mapper}, PRG={_prgBanks}, CHR={_chrBanks})...");
        writer.Write('N');
        writer.Write('E');
        writer.Write('S');
        writer.Write((byte)0x1A);
        writer.Write((byte)_prgBanks);
        writer.Write((byte)_chrBanks);
        byte flags6 = (byte)((string.Equals(_mirroring, "Vertical", StringComparison.OrdinalIgnoreCase) ? 1 : 0) | (_battery ? 0x02 : 0) | ((_mapper & 0x0F) << 4));
        writer.Write(flags6);
        byte flags7 = (byte)(_mapper & 0xF0);
        writer.Write(flags7);
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((byte)0);
        for (int i = 0; i < 5; i++)
            writer.Write((byte)0);

        _logger.WriteLine($"Writing PRG ROM ({prgImage.Length} bytes)...");
        writer.Write(prgImage);
        if (chrImage.Length > 0)
        {
            _logger.WriteLine($"Writing CHR ROM ({chrImage.Length} bytes)...");
            writer.Write(chrImage);
        }
        else
        {
            _logger.WriteLine($"CHR RAM mode (no CHR ROM)...");
        }

        writer.Flush();
        _logger.WriteLine($"ROM complete. Total size: {stream.Length} bytes");
        if (!_mmc3BankedLayout)
        {
            if (_prgBanks <= 2)
                _logger.WriteLine(
                    $"PRG ROM headroom: {prgUsed} bytes used, {vectorAddressesSize} reserved for vectors, {prgImage.Length - vectorAddressesSize - prgUsed} free of {prgImage.Length}");
            if (chrImage.Length > 0)
                _logger.WriteLine($"CHR ROM headroom: {chrUsed} bytes used, 0 reserved, {chrImage.Length - chrUsed} free of {chrImage.Length}");
        }
    }

    internal Program6502 CompileProgram(out ushort sizeOfMain, out ushort locals)
    {
        ValidateRomConfiguration();
        ushort programAddress = _mmc3BankedLayout
            ? Mmc3BankLayout.FixedProgramAddress
            : NESConstants.PrgRomStart;
        return BuildProgram6502(out sizeOfMain, out locals, programAddress);
    }

    void ValidateRomConfiguration()
    {
        ValidateManagedConfiguration();
        if (_mapper < 0 || _mapper > byte.MaxValue)
            throw new InvalidOperationException($"NESMapper must be between 0 and {byte.MaxValue}.");
        if (_prgBanks < 1 || _prgBanks > byte.MaxValue)
            throw new InvalidOperationException($"NESPrgBanks must be between 1 and {byte.MaxValue}.");
        if (_chrBanks < 0 || _chrBanks > byte.MaxValue)
            throw new InvalidOperationException($"NESChrBanks must be between 0 and {byte.MaxValue}.");

        if (!_mmc3BankedLayout && (_prgBankAssets.Count > 0 || _chrBankAssets.Count > 0))
            throw new InvalidOperationException("NESPrgBank and NESChrBank items require NESMmc3BankedLayout=true.");
        if (!_mmc3BankedLayout)
            return;
        if (_mapper != 4)
            throw new InvalidOperationException("NESMmc3BankedLayout requires NESMapper=4.");
        if (_prgBanks < 2)
            throw new InvalidOperationException("NESMmc3BankedLayout requires at least 2 NESPrgBanks.");
        if (_prgBanks > 32)
            throw new InvalidOperationException("NESMmc3BankedLayout supports at most 32 NESPrgBanks (64 physical 8 KiB PRG banks).");
        if (_chrBanks > 32)
            throw new InvalidOperationException("NESMmc3BankedLayout supports at most 32 NESChrBanks (256 physical 1 KiB CHR banks).");
        if (_chrBanks == 0 && _chrBankAssets.Count > 0)
            throw new InvalidOperationException("NESChrBank items cannot be used when NESChrBanks=0 (CHR RAM mode).");
    }

    /// <summary>
    /// Builds a full Program6502 object model representation of the transpiled program.
    /// Uses single-pass transpilation with label references, resolves addresses once,
    /// then the program can emit bytes in a single pass.
    /// </summary>
    /// <param name="sizeOfMain">Output: size of the main program in bytes</param>
    /// <param name="locals">Output: number of local variable bytes</param>
    /// <returns>A Program6502 containing built-ins, main program, and final built-ins</returns>
    public Program6502 BuildProgram6502(
        out ushort sizeOfMain,
        out ushort locals,
        ushort baseAddress = NESConstants.PrgRomStart)
    {
        _logger.WriteLine($"Single-pass transpilation...");
        
        var instructions = ReadStaticVoidMain().ToArray();
        ValidateManagedMethods(instructions);
        bool nativeRenderer = UsedMethods.Contains(nameof(NESLib.ppu_use_native_renderer));
        if (nativeRenderer)
            ValidateNativeRenderer(instructions);

        // Create the base program with built-ins
        var program = Program6502.CreateWithBuiltIns(nativeRenderer);
        program.BaseAddress = baseAddress;
        int preMainSize = program.TotalSize;

        // Register user methods with the reflection cache so Call handler knows about them
        var reflectionCache = new ReflectionCache();
        foreach (var kvp in UserMethodMetadata)
        {
            reflectionCache.RegisterUserMethod(kvp.Key, kvp.Value.argCount, kvp.Value.hasReturnValue);
        }
        var arrayParameters = UserMethodMetadata.ToDictionary(
            kvp => kvp.Key, kvp => kvp.Value.isArrayParam, StringComparer.Ordinal);
        // Register extern methods so Call handler can look up arg counts
        foreach (var kvp in ExternMethods)
        {
            reflectionCache.RegisterExternMethod(kvp.Key, kvp.Value.argCount, kvp.Value.hasReturnValue);
            program.RegisterExternSymbol(kvp.Key);
        }
        foreach (var kvp in NumericTypes)
        {
            if ((UserMethodMetadata.ContainsKey(kvp.Key) || ExternMethods.ContainsKey(kvp.Key))
                && kvp.Value.ReturnType is not (null or PrimitiveTypeCode.Void or PrimitiveTypeCode.Boolean
                    or PrimitiveTypeCode.Byte or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16))
                throw new TranspileException(
                    $"Return type {kvp.Value.ReturnType} is not supported by the NES user/extern-method calling convention. " +
                    "Use a supported return type (byte, sbyte, short, ushort, bool or void); only convert explicitly " +
                    "when the resulting range and truncation semantics are intended.", kvp.Key);
            if (kvp.Value.ReturnType is PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16)
                reflectionCache.RegisterWordReturn(kvp.Key);
        }

        // Build main program block using label references (addresses resolved later)
        var externNames = new HashSet<string>(ExternMethods.Keys, StringComparer.Ordinal);
        var structLayouts = DetectStructLayouts();

        instructions = InlineByteExpressions(instructions, reflectionCache, "main", FinallyRegions("main"));
        foreach (var name in UserMethods.Keys.ToArray())
            UserMethods[name] = InlineByteExpressions(UserMethods[name], reflectionCache, name, FinallyRegions(name));

        // Pre-allocate user-defined static fields so all methods share the same addresses
        var (staticFields, wordStaticFields, staticFieldBytes, staticArrayFields) = PreAllocateStaticFields(instructions);
        if (_methodRegions.Count > 0)
        {
            _selectorShadow = checked((ushort)(NESConstants.LocalStackBase + staticFieldBytes));
            _savedSelector = checked((ushort)(_selectorShadow + 1));
            staticFieldBytes += 2;
            if (staticFieldBytes > NESConstants.MaxLocalBytes)
                throw new TranspileException("Managed MMC3 mapper context exceeds available static RAM.");
        }
        var numericFieldTypes = GetNumericFieldTypes();
        TryFinallyRegion[]? FinallyRegions(string method) =>
            method == "main" ? MainExceptionRegions.Length > 0 ? MainExceptionRegions : null
                : UserMethodExceptionRegions.TryGetValue(method, out var regions) ? regions : null;
        TryFinallyRegion[]? FinallyRegionsForBody(ILInstruction[] body)
        {
            if (ReferenceEquals(body, instructions))
                return FinallyRegions("main");
            foreach (var method in UserMethods)
                if (ReferenceEquals(method.Value, body))
                    return FinallyRegions(method.Key);
            return null;
        }

        // Detect and set up closure struct support
        if (_closureFieldTypes.Count > 0)
        {
            _closureStructLocalIndex = DetectClosureStructLocal(instructions);
            DetectClosureMethods(reflectionCache);
            PreAllocateClosureFields(ref staticFieldBytes);
        }

        // Prove original source ranges before either memory or expression spilling adds conversions.
        var mainCompactInts = GetCompactIntLocalsForMethod(instructions, reflectionCache, "main",
            finallyRegions: FinallyRegions("main"));
        var methodCompactInts = UserMethods.ToDictionary(pair => pair.Key,
            pair => GetCompactIntLocalsForMethod(pair.Value, reflectionCache, pair.Key,
                finallyRegions: FinallyRegions(pair.Key)));
        instructions = MaterializeSharedMemoryAddresses(instructions, reflectionCache, "main", mainCompactInts,
            FinallyRegions("main"));
        foreach (string methodName in UserMethods.Keys.ToArray())
            UserMethods[methodName] = MaterializeSharedMemoryAddresses(UserMethods[methodName], reflectionCache,
                methodName, methodCompactInts[methodName], FinallyRegions(methodName));

        instructions = PreserveExpressionValues(instructions, reflectionCache, "main", mainCompactInts,
            FinallyRegions("main"));
        foreach (var name in UserMethods.Keys.ToArray())
            UserMethods[name] = PreserveExpressionValues(UserMethods[name], reflectionCache, name,
                methodCompactInts[name], FinallyRegions(name));

        ArrayStorageAnalysis ArrayAliasesFor(ILInstruction[] body, string name)
        {
            var parameters = UserMethods.Where(pair => pair.Key != name)
                .ToDictionary(pair => pair.Value, pair => arrayParameters[pair.Key]);
            if (name != "main")
                parameters.Add(body, arrayParameters[name]);
            TryFinallyRegion[]? FinallyRegionsForAliasBody(ILInstruction[] analyzedBody) =>
                ReferenceEquals(analyzedBody, body) ? FinallyRegions(name) : FinallyRegionsForBody(analyzedBody);
            return new ArrayStorageAnalysis(parameters.Keys.Prepend(name == "main" ? body : instructions),
                reflectionCache, parameters, FinallyRegionsForAliasBody);
        }
        instructions = MaterializeConditionalValues(instructions, reflectionCache, "main", mainCompactInts,
            body => ArrayAliasesFor(body, "main"), FinallyRegions("main"));
        foreach (var name in UserMethods.Keys.ToArray())
            UserMethods[name] = MaterializeConditionalValues(UserMethods[name], reflectionCache, name, methodCompactInts[name],
                body => ArrayAliasesFor(body, name), FinallyRegions(name));

        var arrayStorage = new ArrayStorageAnalysis(UserMethods.Values.Prepend(instructions), reflectionCache,
            UserMethods.ToDictionary(pair => pair.Value, pair => arrayParameters[pair.Key]), FinallyRegionsForBody);
        ILInstruction[] RewriteArrays(ILInstruction[] body, string name)
        {
            return ArrayOperandLowering.Rewrite(body, reflectionCache, arrayParameters,
                arrayParameters.TryGetValue(name, out var parameters) ? parameters : null,
                _unsupportedArrayHelperSignatures,
                _closureMethodArgIndex.TryGetValue(name, out int context) ? context : -1,
                arrayStorage, (analysis, selected) =>
                {
                    var types = GetExpressionValueTypes(body, analysis, reflectionCache, name,
                        name == "main" ? mainCompactInts : methodCompactInts[name]);
                    var references = new HashSet<int>(selected.Where(p => types[p] is null &&
                        arrayStorage.GetStorage(body, p) is ArrayStorage.Ram or ArrayStorage.Rom or ArrayStorage.Parameter));
                    return RewriteTypedExpressionValues(body, analysis, selected, types, name, references);
                }, (analysis, read) => CanUseDisplacedByteRead(body, analysis, read, name, arrayStorage),
                FinallyRegions(name));
        }
        instructions = RewriteArrays(instructions, "main");
        foreach (var name in UserMethods.Keys.ToArray())
            UserMethods[name] = RewriteArrays(UserMethods[name], name);

        arrayStorage = new ArrayStorageAnalysis(UserMethods.Values.Prepend(instructions), reflectionCache,
            UserMethods.ToDictionary(pair => pair.Value, pair => arrayParameters[pair.Key]), FinallyRegionsForBody);
        var (staticArrayAliases, fixedArrayAllocations, provenStaticArrayStores) = PreAllocateArrayAliases(
            UserMethods.Values.Prepend(instructions), reflectionCache, ref staticFieldBytes, staticArrayFields,
            UserMethods.ToDictionary(pair => pair.Value, pair => arrayParameters[pair.Key]), FinallyRegionsForBody);
        ValidateStaticArrayInitialization(instructions, UserMethods, reflectionCache, staticArrayAliases.Keys,
            provenStaticArrayStores, FinallyRegionsForBody);

        var byteParameterCalls = NumericTypes.Where(kvp =>
        {
            bool banked = _methodRegions.ContainsKey(kvp.Key);
            return UserMethods.ContainsKey(kvp.Key) && kvp.Value.Parameters.Where((p, index) =>
                    !_closureMethodArgIndex.TryGetValue(kvp.Key, out int closure) || index != closure)
                .All(p => p == PrimitiveTypeCode.Byte || banked && p is PrimitiveTypeCode.SByte or PrimitiveTypeCode.Boolean)
                && (kvp.Value.ReturnType is PrimitiveTypeCode.Byte or PrimitiveTypeCode.Void ||
                    banked && kvp.Value.ReturnType is PrimitiveTypeCode.SByte or PrimitiveTypeCode.Boolean or
                        PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16);
        })
            .ToDictionary(kvp => kvp.Key,
                kvp => _closureMethodArgIndex.TryGetValue(kvp.Key, out int closure) ? closure : -1);
        var byteParameterFrameEntries = byteParameterCalls.Where(pair =>
                UserMethodMetadata[pair.Key].argCount >= 2)
            .ToDictionary(pair => pair.Key, pair => $"{pair.Key}:@parameters_ready", StringComparer.Ordinal);
        Dictionary<string, string> FrameEntriesFor(string caller) => byteParameterFrameEntries
            .Where(pair => !_methodRegions.ContainsKey(pair.Key) || SameManagedRegion(caller, pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        using var writer = new IL2NESWriter(new MemoryStream(), logger: _logger, reflectionCache: reflectionCache)
        {
            Instructions = instructions,
            UsedMethods = UsedMethods,
            UserMethodNames = new HashSet<string>(UserMethods.Keys, StringComparer.Ordinal),
            UserMethodArrayParameters = arrayParameters,
            UnsupportedArrayHelperSignatures = _unsupportedArrayHelperSignatures,
            ByteParameterCalls = byteParameterCalls,
            ByteParameterFrameEntries = FrameEntriesFor("main"),
            ExternMethodNames = externNames,
            WordLocals = DetectWordLocals(instructions, reflectionCache, finallyRegions: MainExceptionRegions),
            StructLayouts = structLayouts,
            BufferFieldSizes = _bufferFieldSizes,
            StaticFieldAddresses = staticFields,
            WordStaticFields = wordStaticFields,
            LocalCount = staticFieldBytes,
            StaticArrayFields = staticArrayFields,
            StaticArrayAliases = staticArrayAliases,
            FixedArrayAllocations = fixedArrayAllocations.TryGetValue(instructions, out var mainAllocations) ? mainAllocations : new(),
            ProvenStaticArrayStores = provenStaticArrayStores.TryGetValue(instructions, out var mainStores) ? mainStores : new(),
            ClosureFieldTypes = _closureFieldTypes.Count > 0 ? _closureFieldTypes : null,
            ClosureFieldLabels = _closureFieldLabels,
            ClosureFieldAddresses = _closureFieldAddresses,
            ClosureStructLocalIndex = _closureStructLocalIndex,
            TryFinallyRegions = MainExceptionRegions.Length > 0 ? MainExceptionRegions : null,
        };

        writer.ConfigureNumericTypes(NumericTypes, numericFieldTypes, _closureNumericFieldTypes);
        writer.StartBlockBuffering();

        // Translate IL to 6502 (single pass - sizeOfMain = 0 since we'll calculate later)
        for (int i = 0; i < writer.Instructions.Length; i++)
        {
            writer.Index = i;
            if (writer.ConsumeSkip(i))
                continue;
            var instruction = writer.Instructions[i];
            
            // Record IL instruction labels for branch targets
            // In single-pass mode, we add labels to the block instead of global dictionary
            var labelName = $"instruction_{instruction.Offset:X2}";
            if (writer.CurrentBlock != null)
            {
                // Add label to next instruction
                writer.CurrentBlock.SetNextLabel(labelName);
            }
            
            // Record block count before processing this instruction
            writer.RecordBlockCount(instruction.Offset);
            if (writer.TryNumericComparison(instruction) || writer.TryNumericShift(instruction))
                continue;
            
            if (instruction.Integer != null)
            {
                writer.Write(instruction, instruction.Integer.Value);
            }
            else if (instruction.String != null)
            {
                writer.Write(instruction, instruction.String);
            }
            else if (instruction.Bytes != null)
            {
                writer.Write(instruction, instruction.Bytes.Value);
            }
            else
            {
                writer.Write(instruction);
            }
        }

        // Add music subroutines BEFORE main (matches cc65 ROM layout)
        int musicSubroutinesSize = Program6502.CalculateMusicSubroutinesSize(UsedMethods);
        program.AddMusicSubroutines(UsedMethods);

        // Get main program as a Block
        var mainBlock = writer.GetMainBlock("main");
        if (mainBlock != null)
        {
            program.AddMainProgram(mainBlock);
            sizeOfMain = (ushort)mainBlock.Size;
        }
        else
        {
            sizeOfMain = 0;
        }
        if (_methodRegions.Count > 0)
            DefineManagedRamLabels(program, writer, staticFields, staticFieldBytes);

        // Transpile user-defined methods into separate blocks
        // Each method's locals must use unique addresses to prevent collisions in nested calls
        int mainLocalCount = writer.LocalCount;
        var methodFrameOffsets = ComputeMethodFrameOffsets(UserMethods, reflectionCache, mainLocalCount, structLayouts,
            _closureStructLocalIndex, _closureFieldTypes.Count > 0 ? _closureFieldTypes : null,
            UserMethods.ToDictionary(pair => pair.Key, pair => fixedArrayAllocations.TryGetValue(pair.Value, out var allocations)
                ? new HashSet<int>(allocations.Keys) : new HashSet<int>(), StringComparer.Ordinal), arrayStorage);
        int userMethodsTotalSize = 0;
        int localHighWater = mainLocalCount;
        foreach (var kvp in UserMethods.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var methodName = kvp.Key;
            var methodIL = kvp.Value;
            int paramCount = UserMethodMetadata.TryGetValue(methodName, out var meta) ? meta.argCount : 0;
            bool[] isArrayParam = meta.isArrayParam ?? Array.Empty<bool>();
            using var methodWriter = new IL2NESWriter(new MemoryStream(), logger: _logger, reflectionCache: reflectionCache)
            {
                Instructions = methodIL,
                UsedMethods = UsedMethods,
                UserMethodNames = new HashSet<string>(UserMethods.Keys, StringComparer.Ordinal),
                UserMethodArrayParameters = arrayParameters,
                UnsupportedArrayHelperSignatures = _unsupportedArrayHelperSignatures,
                ByteParameterCalls = byteParameterCalls,
                ByteParameterFrameEntries = FrameEntriesFor(methodName),
                ExternMethodNames = externNames,
                MethodParamCount = paramCount,
                ParamIsArray = isArrayParam,
                MethodName = methodName,
                WordLocals = DetectWordLocals(methodIL, reflectionCache, methodName,
                    UserMethodExceptionRegions.TryGetValue(methodName, out var methodRegions) ? methodRegions : null),
                StructLayouts = structLayouts,
                BufferFieldSizes = _bufferFieldSizes,
                ByteArrayLabelStartIndex = writer.ByteArrays.Count,
                StringLabelStartIndex = writer.StringTable.Count,
                LocalCount = methodFrameOffsets[methodName],
                StaticFieldAddresses = staticFields,
                WordStaticFields = wordStaticFields,
                StaticArrayFields = staticArrayFields,
                StaticArrayAliases = staticArrayAliases,
                FixedArrayAllocations = fixedArrayAllocations.TryGetValue(methodIL, out var methodAllocations) ? methodAllocations : new(),
                ProvenStaticArrayStores = provenStaticArrayStores.TryGetValue(methodIL, out var methodStores) ? methodStores : new(),
                ClosureFieldTypes = _closureFieldTypes.Count > 0 ? _closureFieldTypes : null,
                ClosureFieldLabels = _closureFieldLabels,
                ClosureFieldAddresses = _closureFieldAddresses,
                ClosureArgIndex = _closureMethodArgIndex.TryGetValue(methodName, out var cai) ? cai : -1,
                TryFinallyRegions = UserMethodExceptionRegions.TryGetValue(methodName, out var umer) ? umer : null,
            };
            methodWriter.ConfigureNumericTypes(NumericTypes, numericFieldTypes, _closureNumericFieldTypes,
                allowBooleanArguments: _methodRegions.ContainsKey(methodName));
            methodWriter.StartBlockBuffering();

            // If method has parameters, emit prologue to push last arg onto cc65 stack
            if (paramCount > 0)
            {
                // byte[] params are 16-bit pointers: use pushax (2 bytes) instead of pusha (1 byte)
                if (isArrayParam.Length > 0 && isArrayParam[paramCount - 1])
                {
                    methodWriter.EmitJSR("pushax");
                    UsedMethods.Add("pushax");
                }
                else
                {
                    methodWriter.EmitJSR("pusha");
                    UsedMethods.Add("pusha");
                }
            }
            bool hasFrameEntry = byteParameterFrameEntries.TryGetValue(methodName, out var frameEntry);
            bool firstLoadIsLastArgument = hasFrameEntry && !_closureMethodArgIndex.ContainsKey(methodName)
                && methodIL.Length > 0 && IL2NESWriter.NumericArgIndex(methodIL[0]) == paramCount - 1;
            if (frameEntry is not null && !firstLoadIsLastArgument)
                methodWriter.CurrentBlock!.SetNextLabel(frameEntry);

            for (int i = 0; i < methodWriter.Instructions.Length; i++)
            {
                methodWriter.Index = i;
                if (methodWriter.ConsumeSkip(i))
                    continue;
                var instruction = methodWriter.Instructions[i];

                var labelName = $"{methodName}_instruction_{instruction.Offset:X2}";
                if (methodWriter.CurrentBlock != null)
                    methodWriter.CurrentBlock.SetNextLabel(labelName);
                methodWriter.RecordBlockCount(instruction.Offset);
                if (methodWriter.TryNumericComparison(instruction) || methodWriter.TryNumericShift(instruction))
                    continue;
                methodWriter.PrepareNumericReturn(instruction);

                if (instruction.Integer != null)
                    methodWriter.Write(instruction, instruction.Integer.Value);
                else if (instruction.String != null)
                    methodWriter.Write(instruction, instruction.String);
                else if (instruction.Bytes != null)
                    methodWriter.Write(instruction, instruction.Bytes.Value);
                else
                    methodWriter.Write(instruction);
                if (i == 0 && firstLoadIsLastArgument)
                {
                    if (frameEntry is not null)
                        methodWriter.CurrentBlock!.SetNextLabel(frameEntry);
                }
            }

            var methodBlock = methodWriter.GetMainBlock(methodName);
            if (methodBlock != null)
            {
                // Label the epilogue so early 'ret' instructions can JMP here
                methodBlock.SetNextLabel($"{methodName}_epilogue");

                // Clean up cc65 stack for params, then return
                // byte[] params take 2 bytes on the cc65 stack, byte params take 1
                if (paramCount > 0)
                {
                    int stackBytes = 0;
                    for (int p = 0; p < paramCount; p++)
                        stackBytes += (p < isArrayParam.Length && isArrayParam[p]) ? 2 : 1;

                    switch (stackBytes)
                    {
                        case 1:
                            methodBlock.Emit(JSR("incsp1"));
                            UsedMethods.Add("incsp1");
                            break;
                        case 2:
                            methodBlock.Emit(JSR("incsp2"));
                            break;
                        default:
                            methodBlock.Emit(LDY((byte)stackBytes));
                            methodBlock.Emit(JSR("addysp"));
                            UsedMethods.Add("addysp");
                            break;
                    }
                }
                methodBlock.Emit(new Instruction(Opcode.RTS, AddressMode.Implied));
                ElideCapturedByteFrame(methodName, methodIL, methodBlock,
                    NESConstants.LocalStackBase + methodWriter.LocalCount);
                program.AddMainProgram(methodBlock);
                userMethodsTotalSize += methodBlock.Size;
                _logger.WriteLine($"User method '{methodName}': {methodBlock.Size} bytes ({paramCount} params)");
            }

            // Collect string/byte array data from user method writers
            foreach (var (label, data) in methodWriter.StringTable)
                writer.MergeStringTableEntry(label, data);
            foreach (var bytes in methodWriter.ByteArrays)
                writer.MergeByteArray(bytes);
            localHighWater = Math.Max(localHighWater, methodWriter.LocalCount);
        }

        foreach (var entry in byteParameterFrameEntries)
        {
            if (!program.FindReferencesTo(entry.Value).Any())
                continue;
            var block = program.GetBlock(entry.Key)!;
            int bytes = UserMethodMetadata[entry.Key].argCount;
            userMethodsTotalSize -= block.Size;
            block.RemoveLast(bytes == 2 ? 2 : 3);
            EmitByteParameterCleanup(block, bytes);
            block.Emit(new Instruction(Opcode.RTS, AddressMode.Implied));
            userMethodsTotalSize += block.Size;
        }

        // Parse and add extern code blocks from .s assembly files using ca65 assembler
        int externBlocksTotalSize = 0;
        bool hasNativeCode = _prgBankAssets.Count > 0;
        var famiToneControls = UsedMethods.Where(IsFamiToneControl).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var nativeLabels = new HashSet<string>(StringComparer.Ordinal);
        if (ExternMethods.Count > 0 || famiToneControls.Length > 0)
        {
            foreach (var assemblyFile in _assemblyFiles)
            {
                var ca65 = new Ca65Assembler();
                using (var reader = assemblyFile.OpenSource())
                {
                    var blocks = ca65.Assemble(reader, assemblyFile.Path);
                    foreach (var block in blocks)
                    {
                        program.AddNativeBlock(block);
                        if (famiToneControls.Length > 0)
                            nativeLabels.UnionWith(DefinedLabels(block));
                        hasNativeCode = true;
                        externBlocksTotalSize += block.Size;
                        _logger.WriteLine($"Extern block '{block.Label}': {block.Size} bytes");
                    }
                }

                // Register label aliases from the assembler (e.g., _famitone_init=FamiToneInit)
                // Import symbols from the assembly that need to resolve to dotnes built-ins
                foreach (var importName in ca65.Imports)
                {
                    _logger.WriteLine($"Assembly import: {importName}");
                }
            }
        }

        foreach (string method in famiToneControls)
        {
            string symbol = $"_{method}";
            if (!nativeLabels.Contains(symbol))
                throw new TranspileException(
                    $"'{method}' needs a linked FamiTone2 driver, but no assembly file defines '{symbol}'. " +
                    "Add the driver's .s file to the project.");
        }

        // Get local count from writer
        locals = (ushort)writer.LocalCount;
        if (OptimizeByteHelpers && TryOptimizeByteHelpers(program, instructions, localHighWater, hasNativeCode,
            out int optimizedLocals, byteParameterFrameEntries))
        {
            locals = (ushort)optimizedLocals;
            userMethodsTotalSize = UserMethods.Keys.Sum(name => program.GetBlock(name)!.Size);
        }

        // Store named ushort[] arrays (note tables) as interleaved 16-bit data (cc65 compatible)
        var noteTableData = new List<(string label, byte[] data)>();
        foreach (var kvp in writer.UShortArrays.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            // Keep raw bytes as-is: interleaved lo/hi pairs (little-endian 16-bit)
            noteTableData.Add((kvp.Key, kvp.Value.ToArray()));
        }

        // Calculate byte array table size
        int byteArrayTableSize = 0;
        foreach (var bytes in writer.ByteArrays)
        {
            byteArrayTableSize += bytes.ToArray().Length;
        }

        // Add note table sizes to the data table size
        foreach (var (_, data) in noteTableData)
        {
            byteArrayTableSize += data.Length;
        }
        
        // Calculate string table size from writer's tracked strings
        int stringTableSize = 0;
        foreach (var (_, data) in writer.StringTable)
        {
            stringTableSize += data.Length;
        }

        // Add final built-ins (before data tables)
        // Program layout: built-ins -> main -> final built-ins -> byte/string tables -> destructor
        if (!_buildingManagedProgram)
            program.ResolveAddresses();

        // Scan emitted blocks for JSR pusha/pushax label references.
        // These may be emitted for byte array/string parameter passing even in programs
        // that use decsp4. We must detect actual usage AFTER code generation (not during
        // EmitJSR) because block buffering can remove instructions before flushing.
        foreach (var block in program.Blocks)
        {
            foreach (var (instr, _) in block.InstructionsWithLabels)
            {
                if (instr.Opcode == Opcode.JSR && instr.Operand is LabelOperand lo
                    && lo.Label is "pusha" or "pushax")
                {
                    UsedMethods.Add(lo.Label);
                }
            }
        }

        // totalSize is used for donelib/copydata - points past the data tables.
        // All sizes are computed from actual block sizes so the layout adjusts automatically
        // if subroutines change.
        int finalBuiltInsSize = Program6502.CalculateFinalBuiltInsSize(locals, UsedMethods);
        ushort totalSize = (ushort)(program.BaseAddress + preMainSize + sizeOfMain + finalBuiltInsSize + musicSubroutinesSize + userMethodsTotalSize + externBlocksTotalSize + byteArrayTableSize + stringTableSize);
        
        program.AddFinalBuiltIns(totalSize, locals, UsedMethods);

        // Add note table data blocks BEFORE byte arrays (matches cc65 layout)
        foreach (var (label, data) in noteTableData)
        {
            program.AddProgramData(data, label);
        }

        // Add byte array data (music data etc.)
        int byteArrayIndex = 0;
        foreach (var bytes in writer.ByteArrays)
        {
            string label = $"bytearray_{byteArrayIndex}";
            program.AddProgramData(bytes.ToArray(), label);
            byteArrayIndex++;
        }
        
        // Add string table with labels for address resolution
        foreach (var (label, data) in writer.StringTable)
        {
            program.AddProgramData(data, label);
        }

        // Add destructor table LAST
        program.AddDestructorTable();

        // Final address resolution
        if (!_buildingManagedProgram)
            program.ResolveAddresses();

        // Log block addresses for diagnostics
        if (!_buildingManagedProgram)
        {
            _logger.WriteLine($"Block layout ({program.Blocks.Count} blocks):");
            ushort diagAddr = program.BaseAddress;
            foreach (var block in program.Blocks)
            {
                _logger.WriteLine($"  ${diagAddr:X4}: [{block.Label}] {block.Size} bytes, data={block.IsDataBlock}");
                diagAddr += (ushort)block.Size;
            }
        }

        _logger.WriteLine($"Single-pass complete. Size of main: {sizeOfMain}, locals: {locals}");

        return program;
    }

    public void Dispose()
    {
        if (!LeaveAssemblyReadersOpen)
        {
            foreach (var assembly in _assemblyFiles)
            {
                assembly.Dispose();
            }
        }
        _pe.Dispose();
    }
}