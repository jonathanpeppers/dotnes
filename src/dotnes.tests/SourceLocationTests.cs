using System.Diagnostics;
using System.Text;
using System.Xml.Linq;
using dotnes.ObjectModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace dotnes.tests;

public sealed class SourceLocationTests : IDisposable
{
    readonly string _directory = Directory.CreateTempSubdirectory("dotnes-source-location-").FullName;

    string AssemblyPath => Path.Combine(_directory, "game.dll");
    string PdbPath => Path.Combine(_directory, "game.pdb");
    string SourcePath => Path.Combine(_directory, "Program.cs");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // The sum on line 6 does not fit in 16 bits.
    const string MainSource = """
        using NES;
        using static NES.NESLib;
        ushort a = peek(0x6000);
        ushort b = peek(0x6001);
        a = (ushort)(a * 256);
        bool wide = a + b > 5;
        poke(0x6002, wide ? (byte)1 : (byte)0);
        while (true) ;
        """;

    const string MethodSource = """
        using NES;
        using static NES.NESLib;
        Check();
        while (true) ;

        static void Check()
        {
            ushort a = peek(0x6000);
            ushort b = peek(0x6001);
            poke(0x6002,
                a + b > 5 ? (byte)1 : (byte)0);
        }
        """;

    // The operands of the division on line 3 are computed first, which moves the division.
    const string SpilledSource = """
        using NES;
        using static NES.NESLib;
        ushort result = (ushort)(rand16() / rand16());
        vram_adr(result);
        while (true) ;
        """;

    const string SignedShiftSource = """
        using NES;
        using static NES.NESLib;
        sbyte value = (sbyte)peek(0x6000);
        byte count = peek(0x6001);
        poke(0x6002, 1);
        poke(0x6000, (byte)(value >> count));
        while (true) ;
        """;

    [Theory]
    [InlineData(SpilledSource, OptimizationLevel.Debug, 3)]
    [InlineData(SpilledSource, OptimizationLevel.Release, 3)]
    [InlineData(MainSource, OptimizationLevel.Debug, 6)]
    [InlineData(MainSource, OptimizationLevel.Release, 6)]
    [InlineData(MethodSource, OptimizationLevel.Debug, 10)]
    [InlineData(MethodSource, OptimizationLevel.Release, 10)]
    public void PortablePdbPointsToTheSourceLine(string source, OptimizationLevel optimization, int line)
    {
        Compile(source, DebugInformationFormat.PortablePdb, optimization);

        var location = Locate(out var error);

        Assert.NotNull(location);
        Assert.Equal(SourcePath, location.Value.File);
        Assert.Equal(line, location.Value.Line);
        Assert.Contains($"IL_{error.ILOffset:X4}", error.Message);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void SignedRuntimeShiftPointsToTheSourceLine(OptimizationLevel optimization)
    {
        Compile(SignedShiftSource, DebugInformationFormat.PortablePdb, optimization);

        Assert.Equal(6, Locate(out var error)?.Line);
        Assert.Contains("shift", error.Message);
    }

    [Fact]
    public void EmbeddedPdbPointsToTheSourceLine()
    {
        Compile(MainSource, DebugInformationFormat.Embedded);

        Assert.False(File.Exists(PdbPath));
        Assert.Equal(6, Locate(out _)?.Line);
    }

    [Fact]
    public void MissingPdbHasNoLocation()
    {
        Compile(MainSource, DebugInformationFormat.PortablePdb);
        File.Delete(PdbPath);

        Assert.Null(Locate(out _));
    }

    [Fact]
    public void DamagedPdbHasNoLocation()
    {
        Compile(MainSource, DebugInformationFormat.PortablePdb);
        byte[] pdb = File.ReadAllBytes(PdbPath);

        File.WriteAllText(PdbPath, "not a PDB");
        Assert.Null(Locate(out _));

        File.WriteAllBytes(PdbPath, pdb[..(pdb.Length / 2)]);
        Assert.Null(Locate(out _));
    }

    [Fact]
    public void PdbOfAnotherBuildHasNoLocation()
    {
        Compile("while (true) ;", DebugInformationFormat.PortablePdb);
        byte[] otherPdb = File.ReadAllBytes(PdbPath);
        Compile(MainSource, DebugInformationFormat.PortablePdb);
        File.WriteAllBytes(PdbPath, otherPdb);

        Assert.Null(Locate(out _));
    }

    [Fact]
    public void HiddenSequencePointHasNoLocation()
    {
        Compile(MainSource.Replace("bool wide", "#line hidden\nbool wide"), DebugInformationFormat.PortablePdb);

        Assert.Null(Locate(out _));
    }

    [Fact]
    public async Task MSBuildReportsTheSourceLine()
    {
        Compile(MainSource, DebugInformationFormat.PortablePdb);

        string output = await Build();

        Assert.Contains($"{SourcePath}(6,", output);
        Assert.Contains("error : In method 'main': Arithmetic at IL_", output);
        Assert.DoesNotContain("MSB4018", output);
        Assert.False(File.Exists(Path.Combine(_directory, "out", "game.nes")));
    }

    [Fact]
    public async Task MSBuildReportsTheOffsetWithoutPdb()
    {
        Compile(MainSource, DebugInformationFormat.PortablePdb);
        File.Delete(PdbPath);

        string output = await Build();

        Assert.Contains("In method 'main': Arithmetic at IL_", output);
        Assert.DoesNotContain("Program.cs(", output);
        Assert.False(File.Exists(Path.Combine(_directory, "out", "game.nes")));
    }

    SourceLocation? Locate(out TranspileException error)
    {
        using var input = File.OpenRead(AssemblyPath);
        using var chr = new StreamReader(Utilities.GetResource("chr_generic.s"));
        using var transpiler = new Transpiler(input, [new AssemblyReader(chr)]);
        error = Assert.Throws<TranspileException>(() => transpiler.Write(new MemoryStream()));
        return transpiler.FindSourceLocation(error, AssemblyPath);
    }

    void Compile(string source, DebugInformationFormat format, OptimizationLevel optimization = OptimizationLevel.Release)
    {
        string frameworkDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var references = new[]
        {
            typeof(object).Assembly.Location,
            Path.Combine(frameworkDirectory, "netstandard.dll"),
            Path.Combine(frameworkDirectory, "System.Runtime.dll"),
            typeof(NESLib).Assembly.Location,
        }.Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("game",
            [CSharpSyntaxTree.ParseText(SourceText.From(source, Encoding.UTF8), path: SourcePath)], references,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, optimizationLevel: optimization, deterministic: true));
        bool embedded = format == DebugInformationFormat.Embedded;
        using var assembly = File.Create(AssemblyPath);
        using var pdb = embedded ? null : File.Create(PdbPath);
        var result = compilation.Emit(assembly, pdb,
            options: new EmitOptions(debugInformationFormat: format, pdbFilePath: PdbPath));
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }

    async Task<string> Build()
    {
        string chrPath = Path.Combine(_directory, "chr_generic.s");
        using (var source = Utilities.GetResource("chr_generic.s"))
        using (var destination = File.Create(chrPath))
            source.CopyTo(destination);
        string outputDirectory = Directory.CreateDirectory(Path.Combine(_directory, "out")).FullName;
        string intermediateDirectory = Directory.CreateDirectory(Path.Combine(_directory, "obj")).FullName;
        string projectPath = Path.Combine(_directory, "game.proj");
        string taskDirectory = Path.GetDirectoryName(typeof(TranspileToNES).Assembly.Location)!;
        new XDocument(
            new XElement("Project",
                new XElement("PropertyGroup",
                    new XElement("TargetPath", AssemblyPath),
                    new XElement("OutputPath", outputDirectory + Path.DirectorySeparatorChar),
                    new XElement("TargetName", "game"),
                    new XElement("IntermediateOutputPath", intermediateDirectory + Path.DirectorySeparatorChar),
                    new XElement("NESMapper", "0"),
                    new XElement("NESPrgBanks", "2"),
                    new XElement("NESChrBanks", "1")),
                new XElement("ItemGroup",
                    new XElement("NESAssembly", new XAttribute("Include", chrPath))),
                new XElement("Import",
                    new XAttribute("Project", Path.Combine(taskDirectory, "dotnes.targets"))))).Save(projectPath);

        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in new[] { "msbuild", projectPath, "-t:Transpile", "-nologo", "-nr:false" })
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
        Task<string> standardError = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException("dotnet msbuild timed out.");
        }
        string output = string.Join(Environment.NewLine, await Task.WhenAll(standardOutput, standardError));
        Assert.NotEqual(0, process.ExitCode);
        return output;
    }
}
