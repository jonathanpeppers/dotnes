using System.Reflection.Metadata;
using dotnes.ObjectModel;

namespace dotnes;

partial class IL2NESWriter
{
    void RemoveToneArgumentSetup()
    {
        if (Instructions == null || _numericValues?.Inputs[Index] is not { Length: 4 } inputs
            || inputs.Any(i => i < 0 || Instructions[i].GetLdcValue() == null)
            || !_blockCountAtILOffset.TryGetValue(Instructions[inputs[0]].Offset, out int start))
            throw new TranspileException("apu_play_tone requires all arguments to be compile-time constants.", MethodName);

        int lastStore = -1;
        for (int i = inputs[0] + 1; i < Index; i++)
        {
            var instruction = Instructions[i];
            if (instruction.GetStlocIndex() != null)
                lastStore = i;
            else if (instruction.GetLdcValue() == null && instruction.OpCode is not (ILOpCode.Dup or ILOpCode.Nop))
                throw new TranspileException("apu_play_tone requires all arguments to be compile-time constants.", MethodName);
        }

        var block = CurrentBlock!;
        if (lastStore < 0)
        {
            RemoveLastInstructions(block.Count - start);
            return;
        }

        // Keep the code through the last assignment, except for calls that push arguments.
        int end = _blockCountAtILOffset[Instructions[lastStore + 1].Offset];
        RemoveLastInstructions(block.Count - end);
        for (int i = block.Count - 1; i >= start; i--)
        {
            if (block[i] is { Opcode: Opcode.JSR, Operand: LabelOperand { Label: "pusha" or "pushax" } })
                block.RemoveAt(i);
        }
    }
}
