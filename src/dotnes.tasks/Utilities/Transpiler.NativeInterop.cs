using System.Reflection.Metadata;
using dotnes.ObjectModel;

namespace dotnes;

partial class Transpiler
{
    /// <summary>
    /// NESLib methods that control FamiTone2 music. The linked driver implements them (cc65 convention: _name).
    /// </summary>
    internal static bool IsFamiToneControl(string method) =>
        method is nameof(NESLib.music_play) or nameof(NESLib.music_pause) or nameof(NESLib.music_stop);

    /// <summary>
    /// The labels that calls can resolve to within a block from a linked assembly file.
    /// </summary>
    static IEnumerable<string> DefinedLabels(Block block)
    {
        if (block.Label != null)
            yield return block.Label;
        for (int i = 0; i < block.Count; i++)
        {
            if (block.GetLabelAt(i) is string label)
                yield return label;
        }
        // Aliases are stored as "alias" or "alias=target"
        foreach (string alias in block.AdditionalLabels ?? [])
            yield return alias.Split('=')[0];
    }

    void ValidateNativeRenderer(ILInstruction[] instructions)
    {
        foreach (var instruction in instructions.Concat(UserMethods.Values.SelectMany(body => body)))
        {
            if (instruction.OpCode is ILOpCode.Call or ILOpCode.Callvirt or ILOpCode.Newobj &&
                instruction.String?.StartsWith("OamScope.", StringComparison.Ordinal) == true)
                throw new TranspileException(
                    "'OamScope' uses the stock renderer and cannot be combined with ppu_use_native_renderer(). " +
                    "Use a native-owned OAM buffer, or remove the native renderer directive.");
        }

        foreach (string method in UsedMethods.OrderBy(name => name, StringComparer.Ordinal))
        {
            bool ownsStockGraphics =
                method.StartsWith("pal_", StringComparison.Ordinal) ||
                method.StartsWith("oam_", StringComparison.Ordinal) ||
                method.StartsWith("vrambuf_", StringComparison.Ordinal) ||
                method is nameof(NESLib.ppu_off) or nameof(NESLib.ppu_on_all) or
                    nameof(NESLib.ppu_on_bg) or nameof(NESLib.ppu_on_spr) or nameof(NESLib.ppu_mask) or
                    nameof(NESLib.scroll) or nameof(NESLib.split) or
                    nameof(NESLib.set_scroll_x) or nameof(NESLib.set_scroll_y) or
                    nameof(NESLib.bank_bg) or nameof(NESLib.bank_spr) or nameof(NESLib.vram_inc) or
                    nameof(NESLib.set_vram_update) or nameof(NESLib.flush_vram_update) or
                    nameof(NESLib.one_vram_buffer) or nameof(NESLib.multi_vram_buffer_horz) or
                    nameof(NESLib.multi_vram_buffer_vert) or nameof(NESLib.clear_vram_buffer) or
                    nameof(NESLib.flush_vram_update_nmi) or nameof(NESLib.color_emphasis) or
                    nameof(NESLib.fade_in) or nameof(NESLib.fade_out) or
                    nameof(NESLib.set_ppu_ctrl_var) or
                    "get_oam_off" or "set_oam_off";
            if (ownsStockGraphics)
            {
                throw new TranspileException(
                    $"'{method}' uses the stock renderer and cannot be combined with ppu_use_native_renderer(). " +
                    "Use native graphics I/O, or remove the native renderer directive.");
            }
        }
    }
}
