using System.Reflection.Emit;
using System.Reflection.Metadata;

namespace dotnes;

/// <summary>
/// Producer identities for evaluation-stack operands, including unchanged values
/// carried across control-flow edges. Differing merge inputs remain unknown.
/// Unknown control-flow inputs are never treated as constants or local values.
/// </summary>
sealed class ILValueAnalysis
{
    static readonly Dictionary<ushort, OpCode> opcodes = typeof(OpCodes).GetFields()
        .Where(f => f.FieldType == typeof(OpCode))
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(op => unchecked((ushort)op.Value));
    static readonly HashSet<string> nesLibMethods = new(typeof(NESLib).GetMethods()
        .Select(method => method.Name), StringComparer.Ordinal);

    public int[][] Inputs { get; }
    public int[][] Outputs { get; }
    public List<int>[] Predecessors { get; }
    // State flow traverses finally handlers; evaluation-stack flow keeps handlers empty.
    public List<int>[] StatePredecessors { get; }
    public List<int>[] Consumers { get; }
    public bool[] ProducesValue { get; }
    public bool[] Escapes { get; }

    public ILValueAnalysis(ILInstruction[] instructions, ReflectionCache reflection, TryFinallyRegion[]? finallyRegions = null)
    {
        Inputs = Enumerable.Range(0, instructions.Length).Select(_ => Array.Empty<int>()).ToArray();
        Outputs = Enumerable.Range(0, instructions.Length).Select(_ => Array.Empty<int>()).ToArray();
        Predecessors = Enumerable.Range(0, instructions.Length).Select(_ => new List<int>()).ToArray();
        Consumers = Enumerable.Range(0, instructions.Length).Select(_ => new List<int>()).ToArray();
        ProducesValue = new bool[instructions.Length];
        Escapes = new bool[instructions.Length];
        var offsets = instructions.Select((instruction, index) => (instruction.Offset, index))
            .ToDictionary(pair => pair.Offset, pair => pair.index);
        var states = new int[]?[instructions.Length];
        var pending = new Queue<int>();
        if (instructions.Length > 0)
        {
            states[0] = Array.Empty<int>();
            pending.Enqueue(0);
        }
        // A leave edge targets the continuation in IL. A finally handler starts
        // with its own empty evaluation stack and must be visited separately.
        if (finallyRegions != null)
        {
            foreach (var region in finallyRegions)
            {
                if (offsets.TryGetValue(region.HandlerOffset, out int entry) && states[entry] == null)
                {
                    states[entry] = Array.Empty<int>();
                    pending.Enqueue(entry);
                }
            }
        }

        void Escape(IEnumerable<int> values)
        {
            foreach (int producer in values)
                if (producer >= 0)
                    Escapes[producer] = true;
        }

        void Merge(int predecessor, int successor, List<int> stack)
        {
            if (successor >= instructions.Length)
            {
                Escape(stack);
                return;
            }
            if (!Predecessors[successor].Contains(predecessor))
                Predecessors[successor].Add(predecessor);
            var old = states[successor];
            if (old == null)
            {
                states[successor] = stack.ToArray();
                pending.Enqueue(successor);
                return;
            }
            if (old.Length != stack.Count)
            {
                int length = Math.Min(old.Length, stack.Count);
                Escape(old.Take(old.Length - length));
                Escape(stack.Take(stack.Count - length));
                var merged = new int[length];
                for (int j = 0; j < length; j++)
                {
                    int left = old[old.Length - length + j], right = stack[stack.Count - length + j];
                    merged[j] = left == right ? left : -1;
                    if (left != right)
                        Escape(new[] { left, right });
                }
                // An unknown deeper stack effect must not erase a known top
                // operand (e.g. a constant loaded immediately before a call).
                if (!old.SequenceEqual(merged))
                {
                    states[successor] = merged;
                    pending.Enqueue(successor);
                }
                return;
            }
            bool changed = false;
            for (int j = 0; j < old.Length; j++)
            {
                if (old[j] == stack[j])
                    continue;
                Escape(new[] { old[j], stack[j] });
                changed |= old[j] != -1;
                old[j] = -1;
            }
            if (changed)
                pending.Enqueue(successor);
        }

        while (pending.Count > 0)
        {
            int i = pending.Dequeue();
            var instruction = instructions[i];
            var stack = new List<int>(states[i]!);
            if (instruction.OpCode == ILOpCode.Dup)
            {
                Inputs[i] = stack.Count > 0 ? new[] { stack[stack.Count - 1] } : new[] { -1 };
                stack.Add(Inputs[i][0]);
            }
            else if (instruction.OpCode == ILOpCode.Ret)
            {
                Inputs[i] = stack.Count == 1 ? new[] { stack[0] } : Array.Empty<int>();
                if (stack.Count != 1)
                    Escape(stack);
                continue;
            }
            else if (!TryGetEffect(instruction, reflection, out int pop, out int push))
            {
                Escape(stack);
                stack.Clear();
            }
            else
            {
                // The reader omits RuntimeHelpers.InitializeArray; its RVA
                // ldtoken represents the initialized array, not a third value.
                if (instruction.OpCode == ILOpCode.Ldtoken && instruction.Bytes != null &&
                    i >= 2 && instructions[i - 1].OpCode == ILOpCode.Dup &&
                    instructions[i - 2].OpCode == ILOpCode.Newarr)
                    pop = 2;
                var inputs = new int[pop];
                for (int j = pop - 1; j >= 0; j--)
                {
                    inputs[j] = stack.Count > 0 ? stack[stack.Count - 1] : -1;
                    if (stack.Count > 0)
                        stack.RemoveAt(stack.Count - 1);
                }
                Inputs[i] = inputs;
                if (push == 1)
                {
                    ProducesValue[i] = true;
                    stack.Add(i);
                }
            }
            if (instruction.OpCode is ILOpCode.Leave or ILOpCode.Leave_s)
            {
                Escape(stack);
                stack.Clear();
            }
            Outputs[i] = stack.ToArray();
            foreach (int target in GetBranchTargets(instruction))
            {
                if (offsets.TryGetValue(target, out int successor))
                    Merge(i, successor, stack);
                else
                    Escape(stack);
            }
            if (!opcodes.TryGetValue((ushort)instruction.OpCode, out var opcode)
                || opcode.FlowControl is not (FlowControl.Branch or FlowControl.Return or FlowControl.Throw))
                Merge(i, i + 1, stack);
            else if (opcode.FlowControl is FlowControl.Return or FlowControl.Throw)
                Escape(stack);
        }

        StatePredecessors = Predecessors.Select(predecessors => new List<int>(predecessors)).ToArray();
        if (finallyRegions != null && finallyRegions.Length > 0)
        {
            foreach (var (instruction, leave) in instructions.Select((instruction, index) => (instruction, index))
                .Where(pair => pair.instruction.OpCode is ILOpCode.Leave or ILOpCode.Leave_s))
            {
                if (ILBranchTargets.GetTarget(instruction) is not int targetOffset
                    || !offsets.TryGetValue(targetOffset, out int target))
                    continue;

                var exitedRegions = finallyRegions
                    .Where(region => instruction.Offset >= region.TryOffset
                        && instruction.Offset < region.TryOffset + region.TryLength
                        && (targetOffset < region.TryOffset
                            || targetOffset >= region.TryOffset + region.TryLength))
                    .OrderBy(region => region.TryLength)
                    .ToArray();
                if (exitedRegions.Length == 0
                    || exitedRegions.Any(region => !offsets.ContainsKey(region.HandlerOffset)))
                    continue;

                if (!offsets.TryGetValue(exitedRegions[0].HandlerOffset, out int firstHandler))
                    continue;
                StatePredecessors[target].Remove(leave);
                AddStateEdge(leave, firstHandler);

                for (int i = 0; i < exitedRegions.Length; i++)
                {
                    int continuationOffset = i + 1 < exitedRegions.Length
                        ? exitedRegions[i + 1].HandlerOffset
                        : targetOffset;
                    if (!offsets.TryGetValue(continuationOffset, out int continuation))
                        continue;
                    var region = exitedRegions[i];
                    for (int end = region.HandlerOffset; end < region.HandlerOffset + region.HandlerLength; end++)
                        if (offsets.TryGetValue(end, out int endIndex)
                            && instructions[endIndex].OpCode == ILOpCode.Endfinally)
                            AddStateEdge(endIndex, continuation);
                }
            }
        }

        for (int i = 0; i < Inputs.Length; i++)
            foreach (int producer in Inputs[i])
                if (producer >= 0)
                    Consumers[producer].Add(i);

        void AddStateEdge(int predecessor, int successor)
        {
            if (!StatePredecessors[successor].Contains(predecessor))
                StatePredecessors[successor].Add(predecessor);
        }
    }

    internal static IEnumerable<int> GetBranchTargets(ILInstruction instruction) => ILBranchTargets.GetTargets(instruction);

    internal static bool IsBranch(ILOpCode code) =>
        opcodes.TryGetValue((ushort)code, out var op)
        && op.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch;

    internal static int? GetBranchTarget(ILInstruction instruction) => ILBranchTargets.GetTarget(instruction);

    static bool TryGetEffect(ILInstruction instruction, ReflectionCache reflection, out int pop, out int push)
    {
        pop = push = 0;
        if (instruction.OpCode == ILOpCode.Call && instruction.String is string method)
        {
            if (method is "InitializeArray" or "RuntimeHelpers.InitializeArray")
            {
                pop = 2;
                return true;
            }
            if (method == "Array.Fill") { pop = 2; return true; }
            if (method == "Array.Copy") { pop = 3; return true; }
            if (!reflection.IsUserMethod(method) && !reflection.IsExternMethod(method)
                && !nesLibMethods.Contains(method))
                return false;
            pop = instruction.CallSignature?.ArgumentCount ?? reflection.GetILNumberOfArguments(method);
            push = (instruction.CallSignature?.ReturnsValue ?? reflection.HasReturnValue(method)) ? 1 : 0;
            return true;
        }
        if (!opcodes.TryGetValue((ushort)instruction.OpCode, out var opcode))
            return false;
        pop = opcode.StackBehaviourPop switch
        {
            StackBehaviour.Pop0 => 0,
            StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
            StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi
                or StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8
                or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
            StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_pop1
                or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8
                or StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8
                or StackBehaviour.Popref_popi_popref => 3,
            _ => -1
        };
        push = opcode.StackBehaviourPush switch
        {
            StackBehaviour.Push0 => 0,
            StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8
                or StackBehaviour.Pushr4 or StackBehaviour.Pushr8 or StackBehaviour.Pushref => 1,
            _ => -1
        };
        return pop >= 0 && push >= 0;
    }
}
