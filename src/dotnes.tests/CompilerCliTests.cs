using System.Diagnostics;

namespace dotnes.tests;

public sealed class CompilerCliTests : IDisposable
{
    const string Usage = "Usage: dotnes.exe";

    readonly string _directory = Path.Combine(Path.GetTempPath(), $"dotnes-cli-{Guid.NewGuid():N}");
    readonly string _dll;
    readonly string _chr;

    public CompilerCliTests()
    {
        Directory.CreateDirectory(_directory);
        _dll = Extract("hello.release.dll");
        _chr = Extract("chr_generic.s");
    }

    [Fact]
    public async Task MissingArgumentsFail()
    {
        foreach (string[] arguments in new[] { Array.Empty<string>(), [_dll], [_dll, ""] })
        {
            var (exitCode, output, error) = await Run(arguments);
            Assert.NotEqual(0, exitCode);
            Assert.Empty(output);
            Assert.Contains(Usage, error);
        }
    }

    [Fact]
    public async Task MissingDllFails()
    {
        string missing = Path.Combine(_directory, "missing.dll");
        var (exitCode, output, error) = await Run(missing, _chr);
        Assert.NotEqual(0, exitCode);
        Assert.Empty(output);
        Assert.Contains($"ERROR: The target path '{missing}' does not exist.", error);
    }

    [Fact]
    public async Task MissingAssemblyFileFails()
    {
        string missing = Path.Combine(_directory, "missing.s");
        var (exitCode, output, error) = await Run(_dll, missing);
        Assert.NotEqual(0, exitCode);
        Assert.Empty(output);
        Assert.Contains($"ERROR: The assembly file '{missing}' does not exist.", error);
        Assert.False(File.Exists(Path.ChangeExtension(_dll, "nes")));
    }

    [Fact]
    public async Task HelpSucceeds()
    {
        var (exitCode, output, error) = await Run("--help");
        Assert.Equal(0, exitCode);
        Assert.Contains(Usage, output);
        Assert.Empty(error);
    }

    [Fact]
    public async Task ValidInputsGenerateRom()
    {
        var (exitCode, _, error) = await Run(_dll, _chr);
        Assert.Equal(0, exitCode);
        Assert.Empty(error);
        byte[] rom = File.ReadAllBytes(Path.ChangeExtension(_dll, "nes"));
        Assert.Equal("NES\x1A"u8.ToArray(), rom[..4]);
    }

    string Extract(string name)
    {
        string path = Path.Combine(_directory, name);
        using var source = Utilities.GetResource(name);
        using var destination = File.Create(path);
        source.CopyTo(destination);
        return path;
    }

    async Task<(int ExitCode, string Output, string Error)> Run(params string[] arguments)
    {
        // This runs from src/dotnes.tests/bin/<configuration>/<framework>/, and src/NuGet.props
        // builds the compiler to bin/<configuration>/ at the root of the repository.
        var framework = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        string compiler = Path.GetFullPath(Path.Combine(framework.FullName, "..", "..", "..", "..", "..",
            "bin", framework.Parent!.Name, "dotnes.dll"));

        var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = _directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(compiler);
        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("dotnes timed out.");
        }
        return (process.ExitCode, await output, await error);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
