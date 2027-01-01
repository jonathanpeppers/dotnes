using System.Text;

namespace dotnes.ObjectModel;

/// <summary>
/// Represents an entire 6502 program with support for address-based indexing,
/// label resolution, and code manipulation.
/// </summary>
public class Program6502
{
    private readonly List<Block> _blocks = new();
    private readonly LabelTable _labels = new();
    private readonly Dictionary<string, ushort> _externalLabels = new();
    private readonly Dictionary<string, ushort> _externBindings = new();
    private readonly HashSet<Block> _nativeBlocks = new();
    private readonly HashSet<string> _externSymbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ushort> _definedLabels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ushort> _linkedLabels = new(StringComparer.Ordinal);
    private bool _coordinatedLayout;
    private bool _addressesValid;

    /// <summary>
    /// Base address where the program is loaded (typically $8000 for NES)
    /// </summary>
    public ushort BaseAddress { get; set; } = 0x8000;

    /// <summary>
    /// All instruction blocks in order
    /// </summary>
    public IReadOnlyList<Block> Blocks => _blocks;

    /// <summary>
    /// Label table for the program
    /// </summary>
    public LabelTable Labels => _labels;

    /// <summary>
    /// Defines an external label (e.g., subroutines from library code).
    /// External labels are preserved across ResolveAddresses() calls.
    /// </summary>
    public void DefineExternalLabel(string name, ushort address)
    {
        _externBindings[name] = address;
        DefineForwardLabel(name, address);
    }

    private void DefineForwardLabel(string name, ushort address)
    {
        _externalLabels[name] = address;
        _labels.DefineOrUpdate(name, address);
        _addressesValid = false;
    }

    internal void RegisterExternSymbol(string name)
    {
        _externSymbols.Add(name);
        _addressesValid = false;
    }

    /// <summary>
    /// Total size in bytes of all blocks (including data blocks)
    /// </summary>
    public int TotalSize
    {
        get
        {
            int size = 0;
            foreach (var block in _blocks)
                size += block.Size;
            return size;
        }
    }

    /// <summary>
    /// Number of blocks in the program
    /// </summary>
    public int BlockCount => _blocks.Count;

    /// <summary>
    /// Gets the instruction at a specific address, or null if not found
    /// </summary>
    public Instruction? this[ushort address]
    {
        get => FindInstructionAt(address);
    }

    /// <summary>
    /// Creates a new named block (subroutine) and adds it to the program
    /// </summary>
    /// <param name="label">Optional label for the block</param>
    /// <returns>The newly created block</returns>
    public Block CreateBlock(string? label = null)
    {
        var block = new Block(label);
        _blocks.Add(block);
        _addressesValid = false;
        return block;
    }

    /// <summary>
    /// Adds an existing block to the program
    /// </summary>
    public void AddBlock(Block block)
    {
        _blocks.Add(block);
        _addressesValid = false;
    }

    internal void AddNativeBlock(Block block)
    {
        _nativeBlocks.Add(block);
        AddBlock(block);
    }

    internal bool IsNativeBlock(Block block) => _nativeBlocks.Contains(block);

    /// <summary>
    /// Inserts a block at a specific index
    /// </summary>
    public void InsertBlock(int index, Block block)
    {
        _blocks.Insert(index, block);
        _addressesValid = false;
    }

    /// <summary>
    /// Removes a block from the program
    /// </summary>
    public bool RemoveBlock(Block block)
    {
        bool removed = _blocks.Remove(block);
        if (removed) _addressesValid = false;
        return removed;
    }

    /// <summary>
    /// Gets a block by its label
    /// </summary>
    public Block? GetBlock(string label)
    {
        return _blocks.FirstOrDefault(b => b.Label == label);
    }

    /// <summary>
    /// Gets the bytes for a specific block (e.g., "main").
    /// Requires that addresses have been resolved via ResolveAddresses().
    /// </summary>
    public byte[] GetMainBlock(string label = "main")
    {
        if (!_addressesValid)
            ResolveAddresses();

        var block = GetBlock(label);
        if (block == null)
            return Array.Empty<byte>();

        // Calculate the starting address for this block
        ushort currentAddress = BaseAddress;
        foreach (var b in _blocks)
        {
            if (b == block)
                break;
            currentAddress += (ushort)b.Size;
        }

        // Emit the block's instructions
        var ms = new MemoryStream(block.Size);
        if (block.IsDataBlock && block.RawData != null)
        {
            ms.Write(block.RawData, 0, block.RawData.Length);
        }
        else
        {
            _labels.CurrentScope = block.Label;
            foreach (var entry in block.InstructionsWithLabels)
            {
                var bytes = entry.Instruction.ToBytes(currentAddress, _labels);
                ms.Write(bytes, 0, bytes.Length);
                currentAddress += (ushort)bytes.Length;
            }
            _labels.CurrentScope = null;
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Adds raw byte data as an inline data block (e.g., lookup tables).
    /// Data blocks are written in order with other blocks.
    /// </summary>
    public void AddRawData(byte[] data, string? label = null)
    {
        var dataBlock = Block.FromRawData(data, label);
        _blocks.Add(dataBlock);
        _addressesValid = false;
    }

    /// <summary>
    /// Recalculates all addresses and resolves labels.
    /// Call this before emitting bytes or after modifying blocks.
    /// </summary>
    public void ResolveAddresses()
    {
        if (_coordinatedLayout)
            ValidateAddressRange();
        _labels.Clear();
        _labels.CurrentScope = null;
        _definedLabels.Clear();
        var nativeSymbols = new Dictionary<string, ushort>(_externBindings);
        var definitionBlocks = new Dictionary<string, Block>(StringComparer.Ordinal);
        var instructionLabels = new HashSet<(Block Block, string Name)>();
        var pendingAliases = new List<(Block Block, string Name, string Target, bool IsInstructionAlias)>();

        void DefineLocalLabel(Block block, string name, ushort address)
        {
            if (_coordinatedLayout && _definedLabels.TryGetValue(name, out ushort previous) &&
                (previous != address || definitionBlocks[name] != block) &&
                !name.StartsWith("_anonymous_code_", StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Program defines duplicate label '{name}' at ${previous:X4} in '{definitionBlocks[name].Label}' " +
                    $"and ${address:X4} in '{block.Label}'.");
            _definedLabels[name] = address;
            definitionBlocks[name] = block;
            _labels.DefineOrUpdate(name, address);
            if (_nativeBlocks.Contains(block))
                nativeSymbols[name] = address;
        }
        
        // Restore external labels
        foreach (var kvp in _externalLabels)
        {
            if (!_coordinatedLayout || _externBindings.ContainsKey(kvp.Key))
                _labels.Define(kvp.Key, kvp.Value);
        }
        foreach (var kvp in _linkedLabels)
        {
            _labels.DefineOrUpdate(kvp.Key, kvp.Value);
            nativeSymbols[kvp.Key] = kvp.Value;
        }

        ushort currentAddress = BaseAddress;

        foreach (var block in _blocks)
        {
            void DefineBlockLabel(string name, ushort address)
            {
                DefineLocalLabel(block, name, address);
            }

            // Define block label (accounting for any label offset)
            if (block.Label != null)
                DefineBlockLabel(block.Label, (ushort)(currentAddress + block.LabelOffset));

            // Define additional labels (aliases) that point to the same block address
            // Format: "aliasName" = same as block label, or "aliasName=targetLabel" for instruction-level aliases
            if (block.AdditionalLabels != null)
            {
                foreach (var alias in block.AdditionalLabels)
                {
                    int eqIdx = alias.IndexOf('=');
                    if (eqIdx > 0)
                    {
                        if (_coordinatedLayout)
                            pendingAliases.Add((block, ScopeLabel(alias.Substring(0, eqIdx), block),
                                ScopeLabel(alias.Substring(eqIdx + 1), block), false));
                        // Instruction-level alias: resolve after instruction labels are defined
                        // (handled below after instruction labels)
                    }
                    else
                    {
                        DefineBlockLabel(_coordinatedLayout ? ScopeLabel(alias, block) : alias,
                            (ushort)(currentAddress + block.LabelOffset));
                    }
                }
            }

            if (block.IsDataBlock)
            {
                // Define internal labels within the data block
                if (block.InternalLabels != null)
                {
                    foreach (var kvp in block.InternalLabels)
                        DefineBlockLabel(_coordinatedLayout ? ScopeLabel(kvp.Key, block) : kvp.Key,
                            (ushort)(currentAddress + kvp.Value));
                }
                // Data blocks just advance the address by their size
                currentAddress += (ushort)block.Size;
            }
            else
            {
                // Define instruction labels and advance address
                foreach (var (instruction, label) in block.InstructionsWithLabels)
                {
                    if (label != null)
                    {
                        string scopedLabel = ScopeLabel(label, block);
                        instructionLabels.Add((block, scopedLabel));
                        DefineBlockLabel(scopedLabel, currentAddress);
                    }
                    currentAddress += (ushort)instruction.Size;
                }
                
                // Resolve label aliases (for IL instructions that don't emit code)
                foreach (var kvp in block.LabelAliases)
                {
                    if (_coordinatedLayout)
                    {
                        pendingAliases.Add((block, ScopeLabel(kvp.Key, block), ScopeLabel(kvp.Value, block), true));
                        continue;
                    }
                    if (_labels.TryResolve(ScopeLabel(kvp.Value, block), out ushort address))
                    {
                        DefineBlockLabel(ScopeLabel(kvp.Key, block), address);
                    }
                }

                // Resolve instruction-level additional labels (e.g., _famitone_init=FamiToneInit)
                if (block.AdditionalLabels != null && !_coordinatedLayout)
                {
                    foreach (var alias in block.AdditionalLabels)
                    {
                        int eqIdx = alias.IndexOf('=');
                        if (eqIdx > 0)
                        {
                            var aliasName = alias.Substring(0, eqIdx);
                            var targetName = alias.Substring(eqIdx + 1);
                            if (_labels.TryResolve(targetName, out ushort address))
                                DefineBlockLabel(aliasName, address);
                        }
                    }
                }
            }
        }

        while (pendingAliases.Count != 0)
        {
            bool resolved = false;
            for (int i = pendingAliases.Count - 1; i >= 0; i--)
            {
                var alias = pendingAliases[i];
                // Re-emitting an IL location can leave an obsolete alias after lowering rewrites.
                if (alias.IsInstructionAlias && !_nativeBlocks.Contains(alias.Block) &&
                    IsILInstructionLabel(alias.Name, alias.Block) && instructionLabels.Contains((alias.Block, alias.Name)))
                {
                    pendingAliases.RemoveAt(i);
                    resolved = true;
                    continue;
                }
                if (!_labels.TryResolve(alias.Target, out ushort address))
                    continue;
                if (_definedLabels.ContainsKey(alias.Target))
                    DefineLocalLabel(alias.Block, alias.Name, address);
                else
                    _labels.DefineOrUpdate(alias.Name, address);
                pendingAliases.RemoveAt(i);
                resolved = true;
            }
            if (!resolved)
                break;
        }

        // Prefer the cc65 spelling, but accept legacy bare native exports/bindings.
        // Resolve on every layout pass so the alias follows branch relaxation.
        foreach (var name in _externSymbols)
        {
            string canonicalName = $"_{name}";
            bool hasCanonical = nativeSymbols.TryGetValue(canonicalName, out ushort canonicalAddress);
            // '_foo' is not the bare spelling of extern '_foo' when it is the cc65 spelling of extern 'foo'
            bool isOtherExtern = name.StartsWith("_", StringComparison.Ordinal) && _externSymbols.Contains(name.Substring(1));
            ushort address = 0;
            bool hasLegacy = !isOtherExtern && nativeSymbols.TryGetValue(name, out address);
            if (hasCanonical && hasLegacy && canonicalAddress != address)
                throw new TranspileException(
                    $"Conflicting native symbols '{canonicalName}' and '{name}' for extern method '{name}'. " +
                    "Export one spelling or make both labels aliases of the same address.");
            if (hasCanonical)
                _labels.DefineOrUpdate(canonicalName, canonicalAddress);
            else if (hasLegacy)
            {
                _labels.DefineOrUpdate(canonicalName, address);
                if (_definedLabels.TryGetValue(name, out ushort localAddress) &&
                    localAddress == address && definitionBlocks.TryGetValue(name, out var owner) &&
                    _nativeBlocks.Contains(owner))
                {
                    _definedLabels[canonicalName] = address;
                    definitionBlocks[canonicalName] = owner;
                }
            }
        }

        PatchPalBrightTables();

        _addressesValid = true;
    }

    /// <summary>
    /// Computes palBrightTableL/H data from the resolved addresses of palBrightTable0-8.
    /// This replaces the previously hardcoded address bytes, making the palette table
    /// references correct regardless of block layout changes.
    /// </summary>
    void PatchPalBrightTables()
    {
        Block? tableL = null, tableH = null;
        foreach (var block in _blocks)
        {
            if (block.Label == nameof(NESLib.palBrightTableL)) tableL = block;
            else if (block.Label == nameof(NESLib.palBrightTableH)) tableH = block;
        }

        if (tableL?.RawData == null || tableH?.RawData == null)
            return;

        const int expectedLength = 9;
        if (tableL.RawData.Length < expectedLength || tableH.RawData.Length < expectedLength)
            throw new InvalidOperationException(
                $"palBrightTableL/H RawData must have at least {expectedLength} elements, got L={tableL.RawData.Length}, H={tableH.RawData.Length}.");

        string[] tableNames =
        [
            nameof(NESLib.palBrightTable0), nameof(NESLib.palBrightTable1), nameof(NESLib.palBrightTable2),
            nameof(NESLib.palBrightTable3), nameof(NESLib.palBrightTable4), nameof(NESLib.palBrightTable5),
            nameof(NESLib.palBrightTable6), nameof(NESLib.palBrightTable7), nameof(NESLib.palBrightTable8)
        ];

        for (int i = 0; i < tableNames.Length; i++)
        {
            if (_labels.TryResolve(tableNames[i], out ushort addr))
            {
                tableL.RawData[i] = (byte)(addr & 0xFF);
                tableH.RawData[i] = (byte)(addr >> 8);
            }
        }
    }

    /// <summary>
    /// Scopes a local label (starting with @) by prefixing it with the block's label.
    /// Non-local labels are returned unchanged.
    /// </summary>
    static string ScopeLabel(string label, Block block)
    {
        if (label.StartsWith("@") && block.Label != null)
        {
            return $"{block.Label}:{label}";
        }
        return label;
    }

    static bool IsILInstructionLabel(string label, Block block)
    {
        if (block.Label == null)
            return false;
        string prefix = block.Label == "main" ? "instruction_" : $"{block.Label}_instruction_";
        if (!label.StartsWith(prefix, StringComparison.Ordinal) || label.Length == prefix.Length)
            return false;
        for (int i = prefix.Length; i < label.Length; i++)
        {
            if (!Uri.IsHexDigit(label[i]))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Emits the program to a byte array
    /// </summary>
    public byte[] ToBytes()
    {
        ResolveAndRelaxBranches();
        if (_coordinatedLayout)
            ValidateDataRelocations();

        var ms = new MemoryStream(TotalSize);
        ushort currentAddress = BaseAddress;

        foreach (var block in _blocks)
        {
            _labels.CurrentScope = block.Label;
            if (block.IsDataBlock && block.RawData != null)
            {
                // Write raw data bytes directly
                ms.Write(block.RawData, 0, block.RawData.Length);

                // Patch relocations: resolve label references to absolute addresses
                if (block.Relocations != null)
                {
                    long savedPos = ms.Position;
                    foreach (var (offset, label) in block.Relocations)
                    {
                        if (_labels.TryResolve(label, out ushort addr))
                        {
                            ms.Position = savedPos - block.RawData.Length + offset;
                            ms.WriteByte((byte)(addr & 0xFF));
                            ms.WriteByte((byte)(addr >> 8));
                        }
                    }
                    ms.Position = savedPos;
                }

                currentAddress += (ushort)block.RawData.Length;
            }
            else
            {
                // Write instructions
                foreach (var entry in block.InstructionsWithLabels)
                {
                    var bytes = entry.Instruction.ToBytes(currentAddress, _labels);
                    ms.Write(bytes, 0, bytes.Length);
                    currentAddress += (ushort)bytes.Length;
                }
            }
        }
        _labels.CurrentScope = null;

        return ms.ToArray();
    }

    internal void ValidateDataRelocations()
    {
        try
        {
            foreach (var block in _blocks)
            {
                _labels.CurrentScope = block.Label;
                if (block.Relocations == null)
                    continue;
                foreach (var (offset, label) in block.Relocations)
                {
                    if (block.RawData == null || offset < 0 || offset > block.RawData.Length - 2)
                        throw new InvalidOperationException($"Invalid data relocation '{label}' at offset {offset}.");
                    if (!_labels.TryResolve(label, out _))
                        throw new InvalidOperationException($"Program contains an unresolved data relocation '{label}'.");
                }
            }
        }
        finally
        {
            _labels.CurrentScope = null;
        }
    }

    /// <summary>
    /// Resolves labels and finalizes all branch trampolines without emitting bytes.
    /// </summary>
    internal void ResolveAndRelaxBranches()
    {
        if (!_addressesValid)
            ResolveAddresses();

        while (true)
        {
            bool anyRelaxed = false;
            ushort addr = BaseAddress;
            foreach (var block in _blocks)
            {
                if (!block.IsDataBlock)
                {
                    _labels.CurrentScope = block.Label;
                    if (block.RelaxBranches(addr, _labels))
                    {
                        anyRelaxed = true;
                        if (_coordinatedLayout)
                            ValidateAddressRange();
                    }
                }
                addr += (ushort)block.Size;
            }
            _labels.CurrentScope = null;
            if (!anyRelaxed)
                break;
            _addressesValid = false;
            ResolveAddresses();
        }
    }

    /// <summary>
    /// Emits the program to a stream
    /// </summary>
    public void WriteTo(Stream stream)
    {
        var bytes = ToBytes();
        stream.Write(bytes, 0, bytes.Length);
    }

    /// <summary>
    /// Finds the instruction at a specific address
    /// </summary>
    public Instruction? FindInstructionAt(ushort targetAddress)
    {
        if (!_addressesValid)
            ResolveAddresses();

        ushort currentAddress = BaseAddress;

        foreach (var block in _blocks)
        {
            foreach (var (instruction, _) in block.InstructionsWithLabels)
            {
                if (currentAddress == targetAddress)
                    return instruction;
                currentAddress += (ushort)instruction.Size;
                if (currentAddress > targetAddress)
                    return null; // Past the target, instruction not at exact address
            }
        }

        return null;
    }

    /// <summary>
    /// Finds all instructions that reference a given label
    /// </summary>
    public IEnumerable<(Block Block, int Index, Instruction Instruction)> FindReferencesTo(string label)
    {
        foreach (var block in _blocks)
        {
            for (int i = 0; i < block.Count; i++)
            {
                var instr = block[i];
                if (instr.Operand is LabelOperand lo && lo.Label == label)
                    yield return (block, i, instr);
                else if (instr.Operand is RelativeOperand ro && ro.Label == label)
                    yield return (block, i, instr);
            }
        }
    }

    /// <summary>
    /// Gets the address of a block
    /// </summary>
    public ushort GetBlockAddress(Block block)
    {
        if (!_addressesValid)
            ResolveAddresses();

        ushort currentAddress = BaseAddress;

        foreach (var b in _blocks)
        {
            if (b == block)
                return currentAddress;
            currentAddress += (ushort)b.Size;
        }

        throw new ArgumentException("Block not found in program", nameof(block));
    }

    /// <summary>
    /// Gets the address of an instruction by block and index
    /// </summary>
    public ushort GetInstructionAddress(Block block, int index)
    {
        if (!_addressesValid)
            ResolveAddresses();

        ushort blockAddress = GetBlockAddress(block);
        return (ushort)(blockAddress + block.GetOffsetAt(index));
    }

    /// <summary>
    /// Validates that all label references can be resolved
    /// </summary>
    /// <returns>List of unresolved labels, empty if all resolved</returns>
    public IReadOnlyList<string> Validate()
    {
        ResolveAddresses();

        var unresolved = new List<string>();

        foreach (var block in _blocks)
        {
            foreach (var (instruction, _) in block.InstructionsWithLabels)
            {
                if (instruction.Operand is LabelOperand lo && !_labels.IsDefined(lo.Label))
                    unresolved.Add(lo.Label);
                else if (instruction.Operand is RelativeOperand ro && !_labels.IsDefined(ro.Label))
                    unresolved.Add(ro.Label);
            }
        }

        return unresolved.Distinct().ToList();
    }

    /// <summary>
    /// Returns a disassembly of the program
    /// </summary>
    public string Disassemble()
    {
        if (!_addressesValid)
            ResolveAddresses();

        var sb = new StringBuilder();
        ushort address = BaseAddress;

        foreach (var block in _blocks)
        {
            if (block.Label != null)
                sb.AppendLine($"{block.Label}:");

            foreach (var (instr, label) in block.InstructionsWithLabels)
            {
                if (label != null)
                    sb.AppendLine($"  {label}:");

                sb.AppendLine($"    ${address:X4}  {instr}");
                address += (ushort)instr.Size;
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Invalidates cached addresses, forcing recalculation on next access
    /// </summary>
    public void InvalidateAddresses()
    {
        _addressesValid = false;
    }

    internal void SetLinkedLabels(IReadOnlyDictionary<string, ushort> labels)
    {
        _coordinatedLayout = true;
        _linkedLabels.Clear();
        foreach (var label in labels)
            _linkedLabels.Add(label.Key, label.Value);
        _addressesValid = false;
    }

    internal void ValidateAddressRange()
    {
        long end = BaseAddress;
        foreach (var block in _blocks)
        {
            if (block.Label != null && (end + block.LabelOffset < 0 || end + block.LabelOffset > ushort.MaxValue))
                throw new InvalidOperationException($"Label '{block.Label}' exceeds the 16-bit CPU address space.");
            if (block.InternalLabels != null)
            {
                foreach (var label in block.InternalLabels)
                {
                    if (end + label.Value < 0 || end + label.Value > ushort.MaxValue)
                        throw new InvalidOperationException($"Label '{label.Key}' exceeds the 16-bit CPU address space.");
                }
            }
            end += block.Size;
        }
        if (end > 0x10000)
            throw new InvalidOperationException(
                $"Program at ${BaseAddress:X4} ({end - BaseAddress} bytes) exceeds the 16-bit CPU address space.");
    }

    internal Dictionary<string, ushort> GetDefinedLabels()
    {
        if (!_addressesValid)
            ResolveAddresses();
        return new Dictionary<string, ushort>(_definedLabels, StringComparer.Ordinal);
    }

    /// <summary>
    /// Gets the labels dictionary for compatibility with NESWriter.
    /// Returns a copy of the current label addresses.
    /// </summary>
    public Dictionary<string, ushort> GetLabels()
    {
        if (!_addressesValid)
            ResolveAddresses();

        var result = new Dictionary<string, ushort>();
        foreach (var kvp in _labels.Labels)
            result[kvp.Key] = kvp.Value;
        return result;
    }

    /// <summary>
    /// Creates a Program6502 with all standard NES built-in subroutines.
    /// Note: Forward references (popa, popax, etc.) are initialized to 0.
    /// Call AddFinalBuiltIns() after adding main program to set actual addresses.
    /// </summary>
    public static Program6502 CreateWithBuiltIns()
        => CreateWithBuiltIns(nativeRenderer: false);

    internal static Program6502 CreateWithBuiltIns(bool nativeRenderer)
    {
        var program = new Program6502 { BaseAddress = 0x8000 };

        // Pre-define forward references with placeholder addresses (0)
        // These will be updated when AddFinalBuiltIns() is called
        program.DefineForwardLabel("popa", 0);
        program.DefineForwardLabel("popax", 0);
        program.DefineForwardLabel("pusha", 0);
        program.DefineForwardLabel("pushax", 0);
        program.DefineForwardLabel("zerobss", 0);
        program.DefineForwardLabel("copydata", 0);
        program.DefineForwardLabel("main", 0);

        // Add all standard built-in subroutines (same order as NESWriter.WriteBuiltIns)
        program.AddBlock(BuiltInSubroutines.Exit());
        program.AddBlock(BuiltInSubroutines.InitPPU());
        program.AddBlock(BuiltInSubroutines.ClearPalette());
        program.AddBlock(BuiltInSubroutines.ClearVRAM());
        program.AddBlock(BuiltInSubroutines.ClearRAM());
        program.AddBlock(BuiltInSubroutines.WaitSync3());
        program.AddBlock(BuiltInSubroutines.DetectNTSC());
        program.AddBlock(BuiltInSubroutines.Nmi(nativeRenderer));
        program.AddBlock(BuiltInSubroutines.DoUpdate());
        program.AddBlock(BuiltInSubroutines.UpdPal());
        program.AddBlock(BuiltInSubroutines.UpdVRAM());
        program.AddBlock(BuiltInSubroutines.SkipUpd());
        program.AddBlock(BuiltInSubroutines.SkipAll(nativeRenderer));
        program.AddBlock(BuiltInSubroutines.SkipNtsc());
        program.AddBlock(BuiltInSubroutines.Irq(nativeRenderer));
        program.AddBlock(BuiltInSubroutines.NmiSetCallback());
        program.AddBlock(BuiltInSubroutines.PalAll());
        program.AddBlock(BuiltInSubroutines.PalCopy());
        program.AddBlock(BuiltInSubroutines.PalBg());
        program.AddBlock(BuiltInSubroutines.PalSpr());
        program.AddBlock(BuiltInSubroutines.PalCol());
        program.AddBlock(BuiltInSubroutines.PalClear());
        program.AddBlock(BuiltInSubroutines.PalSprBright());
        program.AddBlock(BuiltInSubroutines.PalBgBright());
        program.AddBlock(BuiltInSubroutines.PalBright());
        program.AddBlock(BuiltInSubroutines.PpuOff());
        program.AddBlock(BuiltInSubroutines.PpuOnAll());
        program.AddBlock(BuiltInSubroutines.PpuOnOff());
        program.AddBlock(BuiltInSubroutines.PpuOnBg());
        program.AddBlock(BuiltInSubroutines.PpuOnSpr());
        program.AddBlock(BuiltInSubroutines.PpuMask());
        program.AddBlock(BuiltInSubroutines.PpuSystem());
        program.AddBlock(BuiltInSubroutines.GetPpuCtrlVar());
        program.AddBlock(BuiltInSubroutines.SetPpuCtrlVar());
        program.AddBlock(BuiltInSubroutines.OamClear());
        program.AddBlock(BuiltInSubroutines.OamSize());
        program.AddBlock(BuiltInSubroutines.OamHideRest());
        program.AddBlock(BuiltInSubroutines.PpuWaitFrame());
        program.AddBlock(BuiltInSubroutines.PpuWaitNmi());
        program.AddBlock(BuiltInSubroutines.Scroll());
        program.AddBlock(BuiltInSubroutines.BankSpr());
        program.AddBlock(BuiltInSubroutines.BankBg());
        program.AddBlock(BuiltInSubroutines.VramWrite());
        program.AddBlock(BuiltInSubroutines.SetVramUpdate());
        program.AddBlock(BuiltInSubroutines.FlushVramUpdate());
        program.AddBlock(BuiltInSubroutines.VramAdr());
        program.AddBlock(BuiltInSubroutines.VramPut());
        program.AddBlock(BuiltInSubroutines.VramFill());
        program.AddBlock(BuiltInSubroutines.VramInc());
        program.AddBlock(BuiltInSubroutines.NesClock());
        program.AddBlock(BuiltInSubroutines.Delay());

        // Add palette brightness tables as raw data
        // palBrightTableL/H use placeholder arrays; actual values are computed
        // from resolved palBrightTable0-8 addresses in PatchPalBrightTables()
        program.AddRawData(new byte[9], nameof(NESLib.palBrightTableL));
        program.AddRawData(new byte[9], nameof(NESLib.palBrightTableH));
        program.AddRawData(NESLib.palBrightTable0, nameof(NESLib.palBrightTable0));
        program.AddRawData(NESLib.palBrightTable1, nameof(NESLib.palBrightTable1));
        program.AddRawData(NESLib.palBrightTable2, nameof(NESLib.palBrightTable2));
        program.AddRawData(NESLib.palBrightTable3, nameof(NESLib.palBrightTable3));
        program.AddRawData(NESLib.palBrightTable4, nameof(NESLib.palBrightTable4));
        program.AddRawData(NESLib.palBrightTable5, nameof(NESLib.palBrightTable5));
        program.AddRawData(NESLib.palBrightTable6, nameof(NESLib.palBrightTable6));
        program.AddRawData(NESLib.palBrightTable7, nameof(NESLib.palBrightTable7));
        program.AddRawData(NESLib.palBrightTable8, nameof(NESLib.palBrightTable8));

        program.AddBlock(BuiltInSubroutines.Initlib());

        return program;
    }

    /// <summary>
    /// Pre-calculates the total byte size of all final built-in subroutines.
    /// Must match the blocks added by AddFinalBuiltIns.
    /// </summary>
    public static int CalculateFinalBuiltInsSize(ushort locals, HashSet<string>? usedMethods = null)
    {
        int size = 0;
        bool needsDecsp4 = usedMethods?.Contains("decsp4") == true;

        size += BuiltInSubroutines.Donelib(0).Size;
        size += BuiltInSubroutines.Copydata(0).Size;
        if (needsDecsp4) size += BuiltInSubroutines.Decsp4().Size;
        size += BuiltInSubroutines.Popax().Size;
        size += BuiltInSubroutines.Incsp2().Size;
        size += BuiltInSubroutines.Popa().Size;
        bool needsPushaPushax = !needsDecsp4
            || usedMethods?.Contains("scroll") == true || usedMethods?.Contains("split") == true
            || usedMethods?.Contains("pusha") == true || usedMethods?.Contains("pushax") == true;
        if (needsPushaPushax)
        {
            size += BuiltInSubroutines.Pusha().Size;
            size += BuiltInSubroutines.Pushax().Size;
        }
        size += BuiltInSubroutines.Zerobss(locals).Size;
        if (usedMethods != null)
            ForEachOptionalBuiltIn(needsDecsp4, usedMethods, block => size += block.Size);
        return size;
    }

    /// <summary>
    /// Adds the final built-in subroutines that come after main().
    /// </summary>
    public void AddFinalBuiltIns(ushort totalSize, ushort locals, HashSet<string>? usedMethods = null)
    {
        AddBlock(BuiltInSubroutines.Donelib(totalSize));
        AddBlock(BuiltInSubroutines.Copydata(totalSize));

        bool needsDecsp4 = usedMethods?.Contains("decsp4") == true;

        if (needsDecsp4)
            AddBlock(BuiltInSubroutines.Decsp4());

        AddBlock(BuiltInSubroutines.Popax());
        AddBlock(BuiltInSubroutines.Incsp2());
        AddBlock(BuiltInSubroutines.Popa());

        // Pusha/Pushax needed for standard calling convention (not decsp4),
        // but also needed when scroll/split handlers, ldstr/ldloc/vram_write(byte[]),
        // or multi-param user function calls emit JSR pusha/pushax
        bool needsPushaPushax = !needsDecsp4
            || usedMethods?.Contains("scroll") == true || usedMethods?.Contains("split") == true
            || usedMethods?.Contains("pusha") == true || usedMethods?.Contains("pushax") == true;
        if (needsPushaPushax)
        {
            AddBlock(BuiltInSubroutines.Pusha());
            AddBlock(BuiltInSubroutines.Pushax());
        }
        AddBlock(BuiltInSubroutines.Zerobss(locals));

        // Optional methods
        if (usedMethods != null)
            ForEachOptionalBuiltIn(needsDecsp4, usedMethods, AddBlock);
    }

    /// <summary>
    /// Enumerates optional built-in subroutine blocks based on which methods are used.
    /// Shared by CalculateFinalBuiltInsSize (for size calculation) and AddFinalBuiltIns (for emission).
    /// </summary>
    static void ForEachOptionalBuiltIn(bool needsDecsp4, HashSet<string> usedMethods, Action<Block> action)
    {
        // vrambuf_flush depends on vrambuf_end + vrambuf_clear
        if (usedMethods.Contains("vrambuf_flush"))
        {
            usedMethods.Add("vrambuf_end");
            usedMethods.Add("vrambuf_clear");
        }

        // rect_overlap / sprite_overlap depend on addysp for stack cleanup
        if (usedMethods.Contains("rect_overlap") || usedMethods.Contains("sprite_overlap"))
            usedMethods.Add("addysp");

        // nesdoug aliases: pull in their underlying subroutines too.
        // These must be expanded BEFORE any action(...) calls so that both
        // CalculateFinalBuiltInsSize and AddFinalBuiltIns see the same set
        // of used methods. Otherwise size calc would undercount blocks that
        // emission ends up writing on the second pass.
        // get_pad_new wraps pad_trigger (which itself depends on pad_poll).
        if (usedMethods.Contains("get_pad_new"))
        {
            usedMethods.Add("pad_trigger");
            usedMethods.Add("pad_poll");
        }
        // clear_vram_buffer tail-calls vrambuf_clear.
        if (usedMethods.Contains("clear_vram_buffer"))
            usedMethods.Add("vrambuf_clear");
        // multi_vram_buffer_horz/vert share multi_vram_buffer_common and use popa/popax.
        bool needsMultiVramCommon =
            usedMethods.Contains("multi_vram_buffer_horz") || usedMethods.Contains("multi_vram_buffer_vert");

        // pad_poll is needed directly or as a dependency of pad_trigger/pad_state
        if (usedMethods.Contains("pad_poll") || usedMethods.Contains("pad_trigger") || usedMethods.Contains("pad_state"))
            action(BuiltInSubroutines.PadPoll());
        // pad_trigger/pad_state: included when directly called OR via oam_spr+pad_poll pattern
        if (usedMethods.Contains("pad_trigger") || (needsDecsp4 && usedMethods.Contains("pad_poll")))
            action(BuiltInSubroutines.PadTrigger());
        if (usedMethods.Contains("pad_state") || (needsDecsp4 && usedMethods.Contains("pad_poll")))
            action(BuiltInSubroutines.PadState());
        if (usedMethods.Contains("oam_spr"))
            action(BuiltInSubroutines.OamSpr());
        if (usedMethods.Contains("rand8") || usedMethods.Contains("rand"))
        {
            // rand() is another name for rand8(). Only the names the program uses become labels,
            // so a user method can still have the other one.
            var rand8 = BuiltInSubroutines.Rand8();
            if (!usedMethods.Contains("rand8"))
                rand8.Label = "rand";
            else if (usedMethods.Contains("rand"))
                rand8.AdditionalLabels = ["rand"];
            action(rand8);
        }
        if (usedMethods.Contains("rand8") || usedMethods.Contains("set_rand"))
            action(BuiltInSubroutines.SetRand());
        if (usedMethods.Contains("srand"))
            action(BuiltInSubroutines.SRand());
        if (usedMethods.Contains("rand16") || usedMethods.Contains("srand"))
            action(BuiltInSubroutines.Rand());
        if (usedMethods.Contains("oam_meta_spr") || usedMethods.Contains("oam_spr_2x2"))
            action(BuiltInSubroutines.OamMetaSpr());
        if (usedMethods.Contains("oam_meta_spr_pal"))
            action(BuiltInSubroutines.OamMetaSprPal());
        if (usedMethods.Contains("apu_init"))
            action(BuiltInSubroutines.ApuInit());
        if (usedMethods.Contains("vram_unrle"))
            action(BuiltInSubroutines.VramUnrle());
        if (usedMethods.Contains("vram_read"))
            action(BuiltInSubroutines.VramRead());
        if (usedMethods.Contains("split"))
            action(BuiltInSubroutines.Split());
        if (usedMethods.Contains("vrambuf_clear"))
            action(BuiltInSubroutines.VrambufClear());
        if (usedMethods.Contains("vrambuf_put"))
            action(BuiltInSubroutines.VrambufPut());
        if (usedMethods.Contains("vrambuf_end"))
            action(BuiltInSubroutines.VrambufEnd());
        if (usedMethods.Contains("vrambuf_flush"))
            action(BuiltInSubroutines.VrambufFlush());
        if (usedMethods.Contains("nametable_a"))
            action(BuiltInSubroutines.NametableA());
        if (usedMethods.Contains("nametable_b"))
            action(BuiltInSubroutines.NametableB());
        if (usedMethods.Contains("nametable_c"))
            action(BuiltInSubroutines.NametableC());
        if (usedMethods.Contains("nametable_d"))
            action(BuiltInSubroutines.NametableD());
        if (usedMethods.Contains("incsp1"))
            action(BuiltInSubroutines.Incsp1());
        if (usedMethods.Contains("addysp"))
            action(BuiltInSubroutines.Addysp());
        if (usedMethods.Contains("bcd_add"))
            action(BuiltInSubroutines.BcdAdd());
        if (usedMethods.Contains("rect_overlap"))
            action(BuiltInSubroutines.RectOverlap());
        if (usedMethods.Contains("sprite_overlap"))
            action(BuiltInSubroutines.SpriteOverlap());
        if (usedMethods.Contains("waitvsync"))
            action(BuiltInSubroutines.Waitvsync());
        if (usedMethods.Contains("fade_in"))
            action(BuiltInSubroutines.FadeIn());
        if (usedMethods.Contains("fade_out"))
            action(BuiltInSubroutines.FadeOut());
        if (usedMethods.Contains("pal_fade_to"))
            action(BuiltInSubroutines.PalFadeTo());
        // nesdoug aliases: pull in their underlying subroutines too.
        // get_pad_new wraps pad_trigger (which itself depends on pad_poll).
        // clear_vram_buffer tail-calls vrambuf_clear.
        // multi_vram_buffer_horz/vert share multi_vram_buffer_common and use popa/popax.
        // (Dependency expansion happens at the top of this method so size calc and emission agree.)

        if (usedMethods.Contains("irq_set_callback"))
        {
            action(BuiltInSubroutines.IrqSetCallback());
            action(BuiltInSubroutines.IrqWithCallback());
        }

        // nesdoug helpers
        if (usedMethods.Contains("one_vram_buffer"))
            action(BuiltInSubroutines.OneVramBuffer());
        if (usedMethods.Contains("multi_vram_buffer_horz"))
            action(BuiltInSubroutines.MultiVramBufferHorz());
        if (usedMethods.Contains("multi_vram_buffer_vert"))
            action(BuiltInSubroutines.MultiVramBufferVert());
        if (needsMultiVramCommon)
            action(BuiltInSubroutines.MultiVramBufferCommon());
        if (usedMethods.Contains("clear_vram_buffer"))
            action(BuiltInSubroutines.ClearVramBuffer());
        if (usedMethods.Contains("get_pad_new"))
            action(BuiltInSubroutines.GetPadNew());
        if (usedMethods.Contains("get_frame_count"))
            action(BuiltInSubroutines.GetFrameCount());
        if (usedMethods.Contains("seed_rng"))
            action(BuiltInSubroutines.SeedRng());
        if (usedMethods.Contains("set_music_speed"))
            action(BuiltInSubroutines.SetMusicSpeed());
        if (usedMethods.Contains("set_scroll_x"))
            action(BuiltInSubroutines.SetScrollX());
        if (usedMethods.Contains("set_scroll_y"))
            action(BuiltInSubroutines.SetScrollY());
        if (usedMethods.Contains("get_ppu_addr"))
            action(BuiltInSubroutines.GetPpuAddr());
        if (usedMethods.Contains("get_at_addr"))
            action(BuiltInSubroutines.GetAtAddr());
        if (usedMethods.Contains("color_emphasis"))
            action(BuiltInSubroutines.ColorEmphasis());
        if (usedMethods.Contains("flush_vram_update_nmi"))
            action(BuiltInSubroutines.FlushVramUpdateNmi());
    }

    /// <summary>
    /// Calculates the size of music subroutines (music_tick + start_music).
    /// These are emitted before main() to match cc65's ROM layout.
    /// </summary>
    public static int CalculateMusicSubroutinesSize(HashSet<string>? usedMethods = null)
    {
        int size = 0;
        if (usedMethods != null)
        {
            if (usedMethods.Contains("music_tick"))
                size += BuiltInSubroutines.MusicTick().Size;
            if (usedMethods.Contains("start_music"))
                size += BuiltInSubroutines.StartMusic().Size;
        }
        return size;
    }

    /// <summary>
    /// Adds music subroutines (music_tick + start_music) before main().
    /// Matches cc65's ROM layout where music code precedes main().
    /// </summary>
    public void AddMusicSubroutines(HashSet<string>? usedMethods = null)
    {
        if (usedMethods != null)
        {
            if (usedMethods.Contains("music_tick"))
                AddBlock(BuiltInSubroutines.MusicTick());
            if (usedMethods.Contains("start_music"))
                AddBlock(BuiltInSubroutines.StartMusic());
        }
    }

    /// <summary>
    /// Adds the main program block (user's transpiled code).
    /// Should be called after CreateWithBuiltIns() and before AddFinalBuiltIns().
    /// </summary>
    /// <param name="mainBlock">The block containing the transpiled main() function</param>
    public void AddMainProgram(Block mainBlock)
    {
        AddBlock(mainBlock);
    }

    /// <summary>
    /// Adds raw data (byte arrays from the program, string tables, etc.).
    /// Should be called after AddMainProgram() and before AddFinalBuiltIns().
    /// </summary>
    /// <param name="data">The raw data bytes</param>
    /// <param name="label">Optional label for the data</param>
    public void AddProgramData(byte[] data, string? label = null)
    {
        AddRawData(data, label);
    }

    /// <summary>
    /// Adds the destructor table block.
    /// </summary>
    public void AddDestructorTable()
    {
        AddBlock(BuiltInSubroutines.DestructorTable());
    }

    /// <summary>
    /// Gets labels for all built-in subroutines without actually emitting bytes.
    /// This is useful for early label resolution in the transpiler.
    /// </summary>
    /// <returns>Dictionary mapping label names to their addresses</returns>
    public static Dictionary<string, ushort> GetBuiltInLabels()
    {
        var program = CreateWithBuiltIns();
        program.ResolveAddresses();
        return program.GetLabels();
    }

    /// <summary>
    /// Gets the size of the default stock-renderer blocks created by <see cref="CreateWithBuiltIns()"/>.
    /// </summary>
    /// <remarks>
    /// Retained for compatibility. This does not include application code or final built-ins,
    /// and does not describe native-renderer layouts. Use the actual program's
    /// <see cref="TotalSize"/> when computing layout-dependent sizes.
    /// </remarks>
    public static int GetBuiltInSize()
    {
        var program = CreateWithBuiltIns();
        return program.TotalSize;
    }
}
