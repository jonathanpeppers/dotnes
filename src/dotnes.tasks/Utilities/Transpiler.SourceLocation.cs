using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using dotnes.ObjectModel;

namespace dotnes;

/// <summary>A position in a C# source file. Lines and columns start at 1.</summary>
readonly record struct SourceLocation(string File, int Line, int Column, int EndLine, int EndColumn);

partial class Transpiler
{
    /// <summary>The method behind each name that a <see cref="TranspileException"/> can report.</summary>
    readonly Dictionary<string, MethodDefinitionHandle> _methodHandles = new(StringComparer.Ordinal);

    /// <summary>
    /// Finds the source of the instruction that <paramref name="error"/> reports, using the embedded
    /// portable PDB or the one next to <paramref name="assemblyPath"/>. Returns null when there is no
    /// usable PDB or no visible sequence point, so that the caller can report the error without it.
    /// </summary>
    internal SourceLocation? FindSourceLocation(TranspileException error, string assemblyPath)
    {
        if (error.ILOffset is not >= 0 || !_methodHandles.TryGetValue(error.MethodName ?? "main", out var method))
            return null;

        MetadataReaderProvider? provider = null;
        try
        {
            if (!_pe.TryOpenAssociatedPortablePdb(assemblyPath,
                path => File.Exists(path) ? File.OpenRead(path) : null, out provider, out _) || provider == null)
                return null;

            var pdb = provider.GetMetadataReader();
            SequencePoint? closest = null;
            foreach (var point in pdb.GetMethodDebugInformation(method).GetSequencePoints())
            {
                if (point.Offset > error.ILOffset)
                    break;
                closest = point;
            }
            if (closest is not { IsHidden: false } found || found.Document.IsNil)
                return null;

            string file = pdb.GetString(pdb.GetDocument(found.Document).Name);
            return new SourceLocation(file, found.StartLine, found.StartColumn, found.EndLine, found.EndColumn);
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException
            or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            // Symbols only add a location. A damaged PDB must not replace the transpiler error.
            _logger.WriteLine($"Unable to read the symbols of {assemblyPath}: {ex.Message}");
            return null;
        }
        finally
        {
            provider?.Dispose();
        }
    }
}
